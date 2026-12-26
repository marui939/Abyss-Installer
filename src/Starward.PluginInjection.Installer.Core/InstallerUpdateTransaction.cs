using System.Security.Cryptography;

namespace Starward.PluginInjection.Installer;

public sealed class InstallerUpdateHooks
{
    public Func<string, string>? HashFile { get; init; }

    public Action<string, string>? CopyFile { get; init; }

    public Action<string, string>? ReplaceFile { get; init; }

    public Action? AfterReplace { get; init; }
}

public sealed class InstallerUpdateTransaction
{
    private readonly InstallerUpdateHooks _hooks;
    private readonly Func<string, string> _hashFile;
    private readonly Action<string, string> _replaceFile;
    private readonly Action<string, string> _copyFile;
    private string _oldHash = "";
    private FileAttributes _oldAttributes;
    private bool _prepared;
    private bool _committed;

    public InstallerUpdateTransaction(string updaterPath, string targetPath, string expectedHash, InstallerUpdateHooks? hooks = null)
    {
        _hooks = hooks ?? new InstallerUpdateHooks();
        _hashFile = _hooks.HashFile ?? ComputeSha256;
        _copyFile = _hooks.CopyFile ?? CopyFileDurable;
        _replaceFile = _hooks.ReplaceFile ?? ReplaceAtomically;
        UpdaterPath = Path.GetFullPath(updaterPath);
        TargetPath = Path.GetFullPath(targetPath);
        ExpectedHash = expectedHash.Trim().ToLowerInvariant();
        if (ExpectedHash.Length != 64 || !ExpectedHash.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("更新文件摘要格式无效。", nameof(expectedHash));
        }
        BackupPath = "";
        StagingPath = "";
    }

    public string UpdaterPath { get; }

    public string TargetPath { get; }

    public string ExpectedHash { get; }

    public string BackupPath { get; private set; }

    public string StagingPath { get; private set; }

    public bool Committed => _committed;

    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public void Prepare()
    {
        if (_prepared)
        {
            return;
        }
        if (!File.Exists(UpdaterPath))
        {
            throw new FileNotFoundException("更新程序不存在。", UpdaterPath);
        }
        if (!File.Exists(TargetPath) || !TargetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException("待更新的安装器不存在。", TargetPath);
        }
        InstallerPathSafety.EnsureNoReparsePoints(TargetPath);
        string selfHash = _hashFile(UpdaterPath);
        if (!string.Equals(selfHash, ExpectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("更新程序自校验失败。");
        }
        _oldHash = _hashFile(TargetPath).ToLowerInvariant();
        _oldAttributes = File.GetAttributes(TargetPath);
        string directory = Path.GetDirectoryName(TargetPath) ?? throw new InvalidOperationException("目标目录无效。");
        string fileName = Path.GetFileName(TargetPath);
        BackupPath = Path.Combine(directory, $".{fileName}.{_oldHash[..12]}.bak");
        if (!File.Exists(BackupPath) || !string.Equals(_hashFile(BackupPath), _oldHash, StringComparison.OrdinalIgnoreCase))
        {
            string backupTemp = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.bak.tmp");
            try
            {
                _copyFile(TargetPath, backupTemp);
                if (!string.Equals(_hashFile(backupTemp), _oldHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("旧版安装器备份校验失败。");
                }
                if (File.Exists(BackupPath))
                {
                    File.SetAttributes(BackupPath, File.GetAttributes(BackupPath) & ~FileAttributes.ReadOnly);
                }
                File.Move(backupTemp, BackupPath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(backupTemp);
            }
        }
        StagingPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.update");
        try
        {
            _copyFile(UpdaterPath, StagingPath);
            if (!string.Equals(_hashFile(StagingPath), ExpectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("更新暂存文件校验失败。");
            }
        }
        catch
        {
            TryDeleteFile(StagingPath);
            throw;
        }
        _prepared = true;
    }

    public void Commit()
    {
        if (!_prepared || _committed)
        {
            throw new InvalidOperationException("更新事务尚未准备或已经提交。");
        }
        if (!string.Equals(_hashFile(TargetPath).ToLowerInvariant(), _oldHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("目标安装器在更新前发生了变化。");
        }
        if ((_oldAttributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(TargetPath, _oldAttributes & ~FileAttributes.ReadOnly);
        }
        try
        {
            ReplaceWithRetry(StagingPath, TargetPath);
        }
        catch
        {
            try
            {
                if (File.Exists(TargetPath))
                {
                    File.SetAttributes(TargetPath, File.GetAttributes(TargetPath) & ~FileAttributes.ReadOnly);
                    File.SetAttributes(TargetPath, _oldAttributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
                }
            }
            catch (Exception)
            {
            }
            throw;
        }
        _committed = true;
        StagingPath = "";
        _hooks.AfterReplace?.Invoke();
    }

    public void VerifyCommitted()
    {
        if (!_committed)
        {
            throw new InvalidOperationException("更新事务尚未提交。");
        }
        if (!File.Exists(TargetPath) || !string.Equals(_hashFile(TargetPath), ExpectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("覆盖后的安装器校验失败。");
        }
    }

    public bool TryRollback(out string? error)
    {
        error = null;
        if (!_committed)
        {
            CleanupStaging();
            return true;
        }
        string restorePath = "";
        try
        {
            if (!File.Exists(BackupPath) || !string.Equals(_hashFile(BackupPath), _oldHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("旧版安装器备份缺失或校验失败，无法恢复。");
            }
            string directory = Path.GetDirectoryName(TargetPath)!;
            restorePath = Path.Combine(directory, $".{Path.GetFileName(TargetPath)}.{Guid.NewGuid():N}.restore");
            _copyFile(BackupPath, restorePath);
            if (!string.Equals(_hashFile(restorePath), _oldHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("恢复副本校验失败。");
            }
            if (File.Exists(TargetPath))
            {
                FileAttributes current = File.GetAttributes(TargetPath);
                if ((current & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(TargetPath, current & ~FileAttributes.ReadOnly);
                }
                ReplaceWithRetry(restorePath, TargetPath);
            }
            else
            {
                File.Move(restorePath, TargetPath);
            }
            restorePath = "";
            if (!string.Equals(_hashFile(TargetPath), _oldHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("恢复后的安装器校验失败。");
            }
            if ((_oldAttributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(TargetPath, File.GetAttributes(TargetPath) | FileAttributes.ReadOnly);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            TryDeleteFile(restorePath);
        }
    }

    public void CleanupStaging()
    {
        if (!string.IsNullOrEmpty(StagingPath))
        {
            TryDeleteFile(StagingPath);
        }
    }

    public void CleanupOlderBackups()
    {
        try
        {
            string directory = Path.GetDirectoryName(TargetPath)!;
            string pattern = $".{Path.GetFileName(TargetPath)}.*.bak";
            foreach (string backup in Directory.EnumerateFiles(directory, pattern))
            {
                if (!string.Equals(Path.GetFullPath(backup), BackupPath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(backup);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private void ReplaceWithRetry(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                _replaceFile(source, destination);
                return;
            }
            catch (IOException) when (attempt < 4 && _hooks.ReplaceFile is null)
            {
                Thread.Sleep(120 * (1 << attempt));
            }
        }
    }

    private static void ReplaceAtomically(string source, string destination)
    {
        try
        {
            File.Replace(source, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
            return;
        }
        catch (PlatformNotSupportedException)
        {
        }
        File.Move(source, destination, overwrite: true);
    }

    private static void CopyFileDurable(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 131072, FileOptions.SequentialScan);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.SequentialScan);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }
}
