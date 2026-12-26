using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Tests;

public sealed class SecurityRegressionTests
{
    private static readonly string[] OfficialDomains =
    [
        "https://launcher-webstatic.mihoyo.com",
        "https://webstatic.hoyoverse.com",
        "https://app.cognosphere.tech",
    ];

    [Fact]
    public async Task LocalHttpRequestReader_accumulates_fragmented_request_until_complete()
    {
        byte[] request = Encoding.ASCII.GetBytes("POST /api/launcher/launch HTTP/1.1\r\nHost: 127.0.0.1:38272\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");
        using var stream = new FragmentedReadStream(request, maxChunk: 5);

        byte[] received = await LocalHttpRequestReader.ReadAsync(stream, TimeSpan.FromSeconds(2));

        Assert.Equal(request, received);
    }

    [Fact]
    public async Task LocalHttpRequestReader_stops_when_declared_content_length_exceeds_limit()
    {
        byte[] headers = Encoding.ASCII.GetBytes("POST /api/launcher/launch HTTP/1.1\r\nHost: 127.0.0.1:38272\r\nContent-Length: 999999\r\n\r\n");
        using var stream = new FragmentedReadStream(headers, maxChunk: 7);

        byte[] received = await LocalHttpRequestReader.ReadAsync(stream, TimeSpan.FromSeconds(2), maxBytes: 4096);

        Assert.Equal(headers, received);
    }

    [Fact]
    public void HttpGuard_rejects_untrusted_origins_hosts_and_simple_writes()
    {
        foreach (string origin in OfficialDomains)
        {
            Assert.True(LocalHttpSecurity.IsAllowedOrigin(origin, 38271), origin);
            Assert.True(LocalHttpSecurity.IsAllowedWrite(origin, "application/json; charset=utf-8", "1", 38271), origin);
        }
        Assert.True(LocalHttpSecurity.IsAllowedOrigin("http://127.0.0.1:38271", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedOrigin("http://launcher-webstatic.mihoyo.com", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedOrigin("http://127.0.0.1:38272", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedOrigin("https://evil.example", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedOrigin("https://mihoyo.com.evil.example", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedOrigin("null", 38271));

        Assert.True(LocalHttpSecurity.IsAllowedHost("127.0.0.1:38271", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedHost("evil.example:38271", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedHost("127.0.0.1:38272", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedHost(null, 38271));

        Assert.False(LocalHttpSecurity.IsAllowedWrite("https://evil.example", "application/json", "1", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedWrite("https://launcher-webstatic.mihoyo.com", "text/plain", "1", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedWrite("https://launcher-webstatic.mihoyo.com", "application/json", null, 38271));
        Assert.True(LocalHttpSecurity.IsAllowedPreflight("127.0.0.1:38271", "https://launcher-webstatic.mihoyo.com", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedPreflight("evil.example:38271", "https://launcher-webstatic.mihoyo.com", 38271));
        Assert.False(LocalHttpSecurity.IsAllowedPreflight("127.0.0.1:38271", "null", 38271));
    }

    [Fact]
    public void InstallerEngine_rejects_junction_plugin_root_before_touching_target()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        using var pluginTemp = new TempDirectory();
        TestPayload app = TestData.CreatePayload(temp);
        TestPayload plugins = TestData.CreatePayload(pluginTemp, TestData.PluginFiles);
        string target = TestData.CreateBaselineTarget(temp);
        string realPlugins = temp.Combine("RealPlugins");
        Directory.CreateDirectory(realPlugins);
        string junction = temp.Combine("LinkedPlugins");
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{realPlugins}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        using Process? process = Process.Start(start);
        Assert.NotNull(process);
        process!.WaitForExit(5000);
        Assert.Equal(0, process.ExitCode);
        try
        {
            InstallerException ex = Assert.Throws<InstallerException>(() =>
                TestData.CreateEngine(app, target, temp.Combine("work"), plugins: plugins, pluginDirectory: junction).Run());
            Assert.Equal(InstallFailureKind.AccessDenied, ex.Kind);
            Assert.Equal("old-starward-core", File.ReadAllText(Path.Combine(target, "Starward.dll")));
            Assert.Empty(Directory.GetFileSystemEntries(realPlugins));
            Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
        }
        finally
        {
            try { Directory.Delete(junction, recursive: false); } catch { }
        }
    }

    [Fact]
    public void StarwardUninstall_refuses_unknown_or_newer_files_without_writing()
    {
        using var temp = new TempDirectory();
        string target = temp.Combine("Starward");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "host");
        File.WriteAllText(Path.Combine(target, "Starward.PluginInjection.dll"), "injected-marker");
        File.WriteAllText(Path.Combine(target, "Starward.dll"), "newer-official-version");
        PayloadManifest delta = Manifest("Starward.dll", Encoding.UTF8.GetBytes("injected-version"));
        PayloadManifest official = Manifest("Starward.dll", Encoding.UTF8.GetBytes("official-version"));
        PayloadManifest expected = Manifest("Starward.dll", Encoding.UTF8.GetBytes("injected-version"), "Starward.PluginInjection.dll", Encoding.UTF8.GetBytes("injected-marker"));

        InstallerException ex = Assert.Throws<InstallerException>(() =>
            StarwardInjectionMaintenance.Uninstall(target, delta, official, expected));

        Assert.Equal(InstallFailureKind.IncompatibleBase, ex.Kind);
        Assert.Equal("newer-official-version", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.Equal("injected-marker", File.ReadAllText(Path.Combine(target, "Starward.PluginInjection.dll")));
    }

    [Fact]
    public void StarwardOutdatedState_only_allows_update_and_refuses_direct_uninstall()
    {
        using var temp = new TempDirectory();
        string target = temp.Combine("Starward");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "host");
        File.WriteAllText(Path.Combine(target, "Starward.dll"), "older-injected-version");
        File.WriteAllText(Path.Combine(target, "Starward.PluginInjection.dll"), "older-injection-dll");
        byte[] currentInjected = Encoding.UTF8.GetBytes("current-injected-version");
        byte[] official = Encoding.UTF8.GetBytes("official-version");
        PayloadManifest expected = Manifest("Starward.dll", currentInjected, "Starward.PluginInjection.dll", Encoding.UTF8.GetBytes("current-injection-dll"));
        PayloadManifest officialManifest = Manifest("Starward.dll", official);
        PayloadManifest delta = Manifest("Starward.dll", currentInjected);

        Assert.Equal(LauncherInjectionState.Outdated, StarwardInjectionMaintenance.Inspect(target, expected));
        Assert.False(StarwardInjectionMaintenance.CanDirectUninstall(LauncherInjectionState.Outdated));
        Assert.True(StarwardInjectionMaintenance.CanDirectUninstall(LauncherInjectionState.Current));
        InstallerException ex = Assert.Throws<InstallerException>(() =>
            StarwardInjectionMaintenance.Uninstall(target, delta, officialManifest, expected));

        Assert.Equal(InstallFailureKind.IncompatibleBase, ex.Kind);
        Assert.Equal("older-injected-version", File.ReadAllText(Path.Combine(target, "Starward.dll")));
        Assert.Equal("older-injection-dll", File.ReadAllText(Path.Combine(target, "Starward.PluginInjection.dll")));
    }

    [Fact]
    public void StarwardUninstall_removes_stale_injection_dll_when_official_files_already_match()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string target = temp.Combine("Starward");
        Directory.CreateDirectory(target);
        byte[] official = Encoding.UTF8.GetBytes("official-version");
        File.WriteAllText(Path.Combine(target, "Starward.exe"), "host");
        File.WriteAllBytes(Path.Combine(target, "Starward.dll"), official);
        File.WriteAllText(Path.Combine(target, "Starward.PluginInjection.dll"), "stale-old-injection-dll");
        PayloadManifest expected = Manifest("Starward.dll", Encoding.UTF8.GetBytes("current-injected-version"), "Starward.PluginInjection.dll", Encoding.UTF8.GetBytes("current-injection-dll"));
        PayloadManifest officialManifest = Manifest("Starward.dll", official);
        PayloadManifest delta = Manifest("Starward.dll", Encoding.UTF8.GetBytes("current-injected-version"));

        StarwardUninstallResult result = StarwardInjectionMaintenance.Uninstall(target, delta, officialManifest, expected);

        Assert.False(result.AlreadyOriginal);
        Assert.Equal(0, result.RestoredFiles);
        Assert.Contains(result.RemovedFiles, x => x == "Starward.PluginInjection.dll");
        Assert.False(File.Exists(Path.Combine(target, "Starward.PluginInjection.dll")));
        Assert.Equal(official, File.ReadAllBytes(Path.Combine(target, "Starward.dll")));
        Assert.NotNull(result.SafetyBackupDirectory);
        Assert.True(File.Exists(Path.Combine(result.SafetyBackupDirectory!, "Starward.PluginInjection.dll")));
        try { Directory.Delete(result.SafetyBackupDirectory!, recursive: true); } catch { }
    }

    [Fact]
    public void ScopedProcessStopper_only_stops_matching_executable_path()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string exe = temp.Combine("AbyssInjector.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        var start = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "-n 30 127.0.0.1",
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        using Process? process = Process.Start(start);
        Assert.NotNull(process);
        string wrongPath = temp.Combine("different", "AbyssInjector.exe");
        try
        {
            Assert.Equal(0, ScopedProcessStopper.StopProcessesAtPaths("AbyssInjector", wrongPath));
            Assert.False(process!.HasExited);
            Assert.Equal(1, ScopedProcessStopper.StopProcessesAtPaths("AbyssInjector", wrongPath, exe));
            Assert.True(process.WaitForExit(3000));
        }
        finally
        {
            try { if (!process!.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public void ProgramData_acl_helper_requires_protected_owner_and_restricted_rules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        using var temp = new TempDirectory();
        string directory = temp.Combine("Protected");
        Directory.CreateDirectory(directory);
        Assert.False(AbyssProgramData.IsSecurePath(directory, allowUsersRead: true));
        AbyssProgramData.EnsureProtectedDirectory(directory, allowUsersRead: true);
        Assert.True(AbyssProgramData.IsSecurePath(directory, allowUsersRead: true));
        string file = Path.Combine(directory, "trusted.json");
        File.WriteAllText(file, "{}");
        AbyssProgramData.ProtectFile(file, allowUsersRead: true);
        Assert.True(AbyssProgramData.IsSecurePath(file, allowUsersRead: true));
        Assert.False(AbyssProgramData.IsSecurePath(file, allowUsersRead: false));
    }

    [Fact]
    public void MiHoYoRestore_refuses_unknown_newer_resource_without_touching_it()
    {
        using var temp = new TempDirectory();
        byte[] original = "original-feapp"u8.ToArray();
        byte[] patched = "original-feapp-patched"u8.ToArray();
        byte[] newer = "official-newer-feapp"u8.ToArray();
        byte[] patch = CreatePatch(original, patched);
        string install = temp.Combine("miHoYo Launcher");
        string resources = Path.Combine(install, "1.20.1.392", "resources");
        Directory.CreateDirectory(resources);
        string resource = Path.Combine(resources, "feapp.dat");
        File.WriteAllBytes(resource, newer);

        InstallerException ex = Assert.Throws<InstallerException>(() =>
            MiHoYoInjectionMaintenance.RestoreOriginal(install, patch));

        Assert.Equal(InstallFailureKind.IncompatibleBase, ex.Kind);
        Assert.Equal(newer, File.ReadAllBytes(resource));
    }

    private sealed class FragmentedReadStream : MemoryStream
    {
        private readonly int _maxChunk;

        public FragmentedReadStream(byte[] data, int maxChunk)
            : base(data, writable: false)
        {
            _maxChunk = maxChunk;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = Math.Min(buffer.Length, _maxChunk);
            return base.ReadAsync(buffer[..length], cancellationToken);
        }
    }

    private static PayloadManifest Manifest(string path, byte[] data, string? secondPath = null, byte[]? secondData = null)
    {
        var files = new List<PayloadFileEntry>
        {
            new() { Path = path, Length = data.Length, Sha256 = Sha256(data) },
        };
        if (secondPath is not null && secondData is not null)
        {
            files.Add(new PayloadFileEntry { Path = secondPath, Length = secondData.Length, Sha256 = Sha256(secondData) });
        }
        return new PayloadManifest { SchemaVersion = 1, ProductVersion = "test", FileCount = files.Count, Files = files };
    }

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] CreatePatch(byte[] original, byte[] target)
    {
        byte[] suffix = target[original.Length..];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[] { 0x41, 0x42, 0x50, 0x46, 0x31, 0x00 });
        writer.Write((ulong)original.Length);
        writer.Write((ulong)target.Length);
        writer.Write(SHA256.HashData(original));
        writer.Write(SHA256.HashData(target));
        writer.Write((uint)2);
        writer.Write((byte)0);
        writer.Write((ulong)0);
        writer.Write((uint)original.Length);
        writer.Write((byte)1);
        writer.Write((uint)suffix.Length);
        writer.Write(suffix);
        writer.Flush();
        return stream.ToArray();
    }
}
