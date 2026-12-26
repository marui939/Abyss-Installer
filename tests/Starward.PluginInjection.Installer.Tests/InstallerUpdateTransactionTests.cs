using System.Security.Cryptography;
using System.Text;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class InstallerUpdateTransactionTests
{
    [Fact]
    public void Prepare_commit_and_verify_replace_target_and_keep_old_backup()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, byte[] newData) = CreateFiles(temp);
        string oldHash = InstallerUpdateTransaction.ComputeSha256(target);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater));
        transaction.Prepare();
        transaction.Commit();
        transaction.VerifyCommitted();
        Assert.True(transaction.Committed);
        Assert.Equal(newData, File.ReadAllBytes(target));
        Assert.True(File.Exists(transaction.BackupPath));
        Assert.Equal(oldHash, InstallerUpdateTransaction.ComputeSha256(transaction.BackupPath));
        Assert.Equal(oldData, File.ReadAllBytes(transaction.BackupPath));
        Assert.False(File.Exists(transaction.StagingPath));
    }

    [Fact]
    public void Post_commit_failure_restores_old_bytes_and_keeps_backup()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, byte[] newData) = CreateFiles(temp);
        string oldHash = InstallerUpdateTransaction.ComputeSha256(target);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater), new InstallerUpdateHooks
        {
            AfterReplace = () => throw new IOException("injected failure after replace"),
        });
        transaction.Prepare();
        IOException error = Assert.Throws<IOException>(transaction.Commit);
        Assert.Contains("injected", error.Message);
        Assert.True(transaction.Committed);
        Assert.Equal(newData, File.ReadAllBytes(target));
        Assert.True(transaction.TryRollback(out string? rollbackError), rollbackError);
        Assert.Equal(oldData, File.ReadAllBytes(target));
        Assert.Equal(oldHash, InstallerUpdateTransaction.ComputeSha256(target));
        Assert.Equal(oldData, File.ReadAllBytes(transaction.BackupPath));
    }

    [Fact]
    public void Post_commit_hash_mismatch_is_detected_and_rolled_back()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, byte[] newData) = CreateFiles(temp);
        string newHash = InstallerUpdateTransaction.ComputeSha256(updater);
        bool corruptVerification = false;
        var transaction = new InstallerUpdateTransaction(updater, target, newHash, new InstallerUpdateHooks
        {
            HashFile = path =>
            {
                string hash = InstallerUpdateTransaction.ComputeSha256(path);
                return corruptVerification && Path.GetFullPath(path).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase) && hash.Equals(newHash, StringComparison.OrdinalIgnoreCase)
                    ? new string('0', 64)
                    : hash;
            },
            AfterReplace = () => corruptVerification = true,
        });
        transaction.Prepare();
        transaction.Commit();
        Assert.Throws<IOException>(transaction.VerifyCommitted);
        Assert.True(transaction.TryRollback(out string? rollbackError), rollbackError);
        Assert.Equal(oldData, File.ReadAllBytes(target));
        Assert.Equal(oldData, File.ReadAllBytes(transaction.BackupPath));
    }

    [Fact]
    public void Readonly_target_is_replaced_and_readonly_attribute_is_restored_on_rollback()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, _) = CreateFiles(temp);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater), new InstallerUpdateHooks
        {
            AfterReplace = () => throw new IOException("rollback this update"),
        });
        try
        {
            transaction.Prepare();
            Assert.Throws<IOException>(transaction.Commit);
            Assert.True(transaction.TryRollback(out string? rollbackError), rollbackError);
            Assert.Equal(oldData, File.ReadAllBytes(target));
            Assert.True((File.GetAttributes(target) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            ClearReadOnly(target);
            if (File.Exists(transaction.BackupPath))
            {
                ClearReadOnly(transaction.BackupPath);
            }
        }
    }

    [Fact]
    public void Readonly_target_updates_successfully_without_leaving_readonly_flag()
    {
        using var temp = new TempDirectory();
        (string updater, string target, _, byte[] newData) = CreateFiles(temp);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater));
        try
        {
            transaction.Prepare();
            transaction.Commit();
            transaction.VerifyCommitted();
            Assert.Equal(newData, File.ReadAllBytes(target));
            Assert.True((File.GetAttributes(target) & FileAttributes.ReadOnly) == 0);
        }
        finally
        {
            ClearReadOnly(target);
            if (File.Exists(transaction.BackupPath))
            {
                ClearReadOnly(transaction.BackupPath);
            }
        }
    }

    [Fact]
    public void Backup_failure_leaves_target_untouched()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, _) = CreateFiles(temp);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater), new InstallerUpdateHooks
        {
            CopyFile = (source, destination) =>
            {
                if (destination.EndsWith(".bak.tmp", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("injected backup failure");
                }
                File.Copy(source, destination, overwrite: false);
            },
        });
        Assert.Throws<IOException>(transaction.Prepare);
        Assert.False(transaction.Committed);
        Assert.Equal(oldData, File.ReadAllBytes(target));
        Assert.True(transaction.TryRollback(out _));
    }

    [Fact]
    public void Target_changed_between_prepare_and_commit_aborts_before_replace()
    {
        using var temp = new TempDirectory();
        (string updater, string target, byte[] oldData, _) = CreateFiles(temp);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater));
        transaction.Prepare();
        byte[] changed = Encoding.UTF8.GetBytes("changed-concurrently-old");
        File.WriteAllBytes(target, changed);
        Assert.Throws<IOException>(transaction.Commit);
        Assert.False(transaction.Committed);
        Assert.Equal(changed, File.ReadAllBytes(target));
        Assert.Equal(oldData, File.ReadAllBytes(transaction.BackupPath));
        Assert.True(transaction.TryRollback(out _));
    }

    [Fact]
    public void Rollback_reports_failure_when_backup_is_missing()
    {
        using var temp = new TempDirectory();
        (string updater, string target, _, byte[] newData) = CreateFiles(temp);
        var transaction = new InstallerUpdateTransaction(updater, target, InstallerUpdateTransaction.ComputeSha256(updater));
        transaction.Prepare();
        transaction.Commit();
        File.Delete(transaction.BackupPath);
        Assert.False(transaction.TryRollback(out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(newData, File.ReadAllBytes(target));
    }

    private static (string Updater, string Target, byte[] OldData, byte[] NewData) CreateFiles(TempDirectory temp)
    {
        string updater = temp.Combine("downloaded-new.exe");
        string target = temp.Combine("安装器 target.exe");
        byte[] oldData = Encoding.UTF8.GetBytes("old-installer-binary-v120");
        byte[] newData = Encoding.UTF8.GetBytes("new-installer-binary-v121-with-different-content");
        File.WriteAllBytes(updater, newData);
        File.WriteAllBytes(target, oldData);
        return (updater, target, oldData, newData);
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        catch (Exception)
        {
        }
    }
}
