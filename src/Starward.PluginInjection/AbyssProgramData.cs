using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Starward.PluginInjection;

[SupportedOSPlatform("windows")]
public static class AbyssProgramData
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AbyssLauncher");

    public static string InstallerWorkDirectory => Path.Combine(Root, "installer-work");

    public static string ServiceDirectory => Path.Combine(Root, "service");

    public static string InjectionStagingDirectory => Path.Combine(Root, "injection-staging");

    public static string ResultsDirectory => Path.Combine(Root, "results");

    public static string TrustManifestPath => Path.Combine(Root, "trusted-plugins.json");

    public static void EnsureRoot()
    {
        EnsureProtectedDirectory(Root, allowUsersRead: true);
    }

    public static void EnsureProtectedDirectory(string path, bool allowUsersRead)
    {
        string full = Path.GetFullPath(path);
        if (HasReparsePointInExistingPath(full))
        {
            throw new IOException($"受保护目录路径包含重解析点：{full}");
        }
        Directory.CreateDirectory(full);
        if (HasReparsePointInExistingPath(full))
        {
            throw new IOException($"受保护目录路径包含重解析点：{full}");
        }
        try
        {
            var security = NewDirectorySecurity(allowUsersRead);
            new DirectoryInfo(full).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            throw new IOException($"无法设置受保护目录 ACL：{full}", ex);
        }
        if (!IsSecurePath(full, allowUsersRead))
        {
            throw new IOException($"受保护目录 ACL 校验失败：{full}");
        }
    }

    public static void ProtectFile(string path, bool allowUsersRead = true)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full) || HasReparsePointInExistingPath(full))
        {
            throw new IOException($"受保护文件不存在或包含重解析点：{full}");
        }
        try
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            AddRules(security, allowUsersRead, InheritanceFlags.None);
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            new FileInfo(full).SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            throw new IOException($"无法设置受保护文件 ACL：{full}", ex);
        }
        if (!IsSecurePath(full, allowUsersRead))
        {
            throw new IOException($"受保护文件 ACL 校验失败：{full}");
        }
    }

    public static bool IsSecurePath(string path, bool allowUsersRead)
    {
        try
        {
            string full = Path.GetFullPath(path);
            bool isDirectory = Directory.Exists(full);
            bool isFile = File.Exists(full);
            if ((!isDirectory && !isFile) || HasReparsePointInExistingPath(full))
            {
                return false;
            }
            FileSystemSecurity security = isDirectory
                ? new DirectoryInfo(full).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new FileInfo(full).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (!security.AreAccessRulesProtected)
            {
                return false;
            }
            SecurityIdentifier? owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || !IsTrustedOwner(owner))
            {
                return false;
            }
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }
                SecurityIdentifier sid = (SecurityIdentifier)rule.IdentityReference;
                if (IsPrivilegedSid(sid))
                {
                    continue;
                }
                if (allowUsersRead && sid.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)))
                {
                    FileSystemRights unsafeRights = rule.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                    if (unsafeRights != 0)
                    {
                        return false;
                    }
                    continue;
                }
                return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static DirectorySecurity NewDirectorySecurity(bool allowUsersRead)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags flags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        AddRules(security, allowUsersRead, flags);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return security;
    }

    private static void AddRules(FileSystemSecurity security, bool allowUsersRead, InheritanceFlags flags)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, flags, PropagationFlags.None, AccessControlType.Allow));
        if (allowUsersRead)
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, flags, PropagationFlags.None, AccessControlType.Allow));
        }
    }

    private static bool IsTrustedOwner(SecurityIdentifier owner)
    {
        return owner.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null))
            || owner.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
    }

    private static bool IsPrivilegedSid(SecurityIdentifier sid)
    {
        return sid.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null))
            || sid.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
    }

    private static bool HasReparsePointInExistingPath(string path)
    {
        string current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(current);
            if (parent is null || parent == current)
            {
                break;
            }
            current = parent;
        }
        return false;
    }
}
