using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Starward.PluginInjection;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Abyss;

internal sealed class AbyssInjectorService
{
    public const int Port = 38271;

    private const string MutexName = "Local\\AbyssLauncher.SettingsAgent";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();

    private readonly object _pluginGate = new();

    private readonly object _logGate = new();

    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AbyssLauncher");

    private AbyssLauncherSettings _settings = new();

    private TcpListener? _listener;

    private volatile bool _shuttingDown;

    public static int Run()
    {
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            return 0;
        }
        return new AbyssInjectorService().Execute();
    }

    private string LogPath => Path.Combine(_root, "logs", "settings-agent.log");

    private int Execute()
    {
        try
        {
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            _settings = PluginLocation.LoadSettings();
        }
        catch (Exception ex)
        {
            Log($"初始化设置失败：{ex.Message}");
        }

        var listener = new TcpListener(IPAddress.Loopback, Port);
        _listener = listener;
        try
        {
            listener.Start(32);
        }
        catch (Exception ex)
        {
            Log($"端口 {Port} 监听失败：{ex.Message}");
            return 1;
        }
        Log($"设置代理已启动（仅配置，不访问游戏进程），pid={Environment.ProcessId}");
        var lifecycle = new Thread(SettingsAgentLifecycleLoop)
        {
            IsBackground = true,
            Name = "AbyssSettingsAgentLifecycle",
        };
        lifecycle.Start();
        while (true)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch (Exception ex)
            {
                if (_shuttingDown)
                {
                    return 0;
                }
                Log($"accept 失败：{ex.Message}");
                continue;
            }
            _ = Task.Run(() => HandleClient(client));
        }
    }

    private void SettingsAgentLifecycleLoop()
    {
        long started = Environment.TickCount64;
        long absentSince = 0;
        bool launcherObserved = false;
        while (!_shuttingDown)
        {
            Thread.Sleep(400);
            bool running;
            try
            {
                running = Process.GetProcessesByName("HYP").Any(x =>
                {
                    try { return !x.HasExited; }
                    catch (Exception) { return false; }
                    finally { x.Dispose(); }
                });
            }
            catch (Exception)
            {
                running = false;
            }
            long now = Environment.TickCount64;
            if (running)
            {
                launcherObserved = true;
                absentSince = 0;
                continue;
            }
            if (!launcherObserved && now - started < 8000)
            {
                continue;
            }
            if (absentSince == 0)
            {
                absentSince = now;
                continue;
            }
            if (now - absentSince >= 1200)
            {
                Log("米哈游启动器已退出，设置代理自动结束。");
                _shuttingDown = true;
                try { _listener?.Stop(); } catch (Exception) { }
                return;
            }
        }
    }

    private AbyssLauncherSettings ReloadSettings()
    {
        AbyssLauncherSettings latest = PluginLocation.LoadSettings();
        lock (_gate)
        {
            _settings = latest;
        }
        return latest;
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using NetworkStream stream = client.GetStream();
                byte[] requestBytes = await LocalHttpRequestReader.ReadAsync(stream, TimeSpan.FromSeconds(5));
                if (requestBytes.Length == 0)
                {
                    return;
                }
                int headerEnd = FindHeaderEnd(requestBytes);
                if (headerEnd < 0)
                {
                    return;
                }
                string headerText = Encoding.ASCII.GetString(requestBytes, 0, headerEnd);
                string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    return;
                }
                string method = requestLine[0].ToUpperInvariant();
                string path = requestLine[1].Split('?')[0];
                string? host = LocalHttpSecurity.GetHeader(lines, "Host");
                string? origin = LocalHttpSecurity.GetHeader(lines, "Origin");
                if (!LocalHttpSecurity.IsAllowedHost(host, Port))
                {
                    await WriteRejectedAsync(stream, origin, "Host 校验失败。");
                    return;
                }
                if (method == "OPTIONS")
                {
                    if (!LocalHttpSecurity.IsAllowedPreflight(host, origin, Port))
                    {
                        await WriteRejectedAsync(stream, origin, "请求来源不受信任。");
                        return;
                    }
                    await WriteResponseAsync(stream, 204, "No Content", [], origin);
                    return;
                }
                if (!LocalHttpSecurity.IsAllowedOrigin(origin, Port))
                {
                    await WriteRejectedAsync(stream, origin, "请求来源不受信任。");
                    return;
                }
                if (method == "POST" && !LocalHttpSecurity.IsAllowedWrite(origin, LocalHttpSecurity.GetHeader(lines, "Content-Type"), LocalHttpSecurity.GetHeader(lines, LocalHttpSecurity.ClientHeaderName), Port))
                {
                    await WriteRejectedAsync(stream, origin, "写请求缺少受信任的客户端标识或 JSON 类型。");
                    return;
                }
                int contentLength = 0;
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(line[(colon + 1)..].Trim(), out contentLength);
                    }
                }
                if (contentLength < 0 || contentLength > 64 * 1024)
                {
                    await WriteResponseAsync(stream, 413, "Payload Too Large", JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "请求体过大。" }, JsonOptions), origin);
                    return;
                }
                string body = contentLength > 0 && requestBytes.Length >= headerEnd + 4 + contentLength
                    ? Encoding.UTF8.GetString(requestBytes, headerEnd + 4, contentLength)
                    : "";
                object response = Route(method, path, body);
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", payload, origin);
            }
            catch (Exception ex)
            {
                Log($"处理请求失败：{ex.Message}");
            }
        }
    }

    private object Route(string method, string path, string body)
    {
        try
        {
            if (method == "GET" && path is "/api/status" or "/api/ping")
            {
                return BuildStatus();
            }
            if (method == "POST" && path == "/api/settings")
            {
                using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                if (doc.RootElement.TryGetProperty("enabled", out JsonElement enabledElement) && enabledElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    AbyssLauncherSettings latest = ReloadSettings();
                    latest.Enabled = enabledElement.GetBoolean();
                    PluginLocation.SaveSettings(latest);
                    lock (_gate)
                    {
                        _settings = latest;
                    }
                    Log($"注入总开关：{latest.Enabled}");
                }
                if (doc.RootElement.TryGetProperty("ignoreGameVersionRestriction", out JsonElement ignoreElement) && ignoreElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    AbyssLauncherSettings latest = ReloadSettings();
                    bool ignore = ignoreElement.GetBoolean();
                    latest.IgnoreGameVersionRestriction = ignore;
                    if (ignore)
                    {
                        string? gameExecutable = AbyssLaunchBroker.LocateGameExecutable();
                        string gameVersion = PluginGameVersionGuard.ReadGameVersion(gameExecutable is null ? null : Path.GetDirectoryName(gameExecutable));
                        PluginCatalogResult rawCatalog = PluginCatalog.Scan(null, PluginTrust.Load(PluginTrust.DefaultManifestPath), gameVersion: gameVersion);
                        latest.IgnoreGameVersionRestrictionVersion = gameVersion;
                        latest.IgnoreGameVersionRestrictionForMain = rawCatalog.IsMainVersionMismatch;
                    }
                    else
                    {
                        latest.IgnoreGameVersionRestrictionVersion = null;
                        latest.IgnoreGameVersionRestrictionForMain = false;
                    }
                    PluginLocation.SaveSettings(latest);
                    lock (_gate)
                    {
                        _settings = latest;
                    }
                    Log($"忽略游戏版本限制：{latest.IgnoreGameVersionRestriction}；版本={latest.IgnoreGameVersionRestrictionVersion}；主插件不兼容={latest.IgnoreGameVersionRestrictionForMain}");
                }
                return BuildStatus();
            }
            if (method == "POST" && path == "/api/plugins/trust")
            {
                using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                string folder = doc.RootElement.TryGetProperty("folder", out JsonElement folderElement) ? folderElement.GetString() ?? "" : "";
                bool trusted = doc.RootElement.TryGetProperty("trusted", out JsonElement trustedElement) && trustedElement.GetBoolean();
                PluginOperationResult result;
                lock (_pluginGate)
                {
                    PluginCatalogResult catalog = PluginCatalog.Scan(null, PluginTrust.Load(PluginTrust.DefaultManifestPath));
                    InstalledPlugin? plugin = catalog.Plugins.FirstOrDefault(x => x.FolderName.Equals(folder, StringComparison.OrdinalIgnoreCase));
                    result = plugin is null
                        ? new PluginOperationResult(false, $"找不到插件：{folder}")
                        : PluginCatalog.SetTrusted(catalog.RootPath, plugin, trusted);
                }
                Log($"修改插件信任 {folder} trusted={trusted} success={result.Success} error={result.Error}");
                var status = BuildStatus();
                status["operation"] = new Dictionary<string, object?> { ["success"] = result.Success, ["error"] = result.Error };
                return status;
            }
            if (method == "POST" && path == "/api/plugins/toggle")
            {
                using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                string folder = doc.RootElement.TryGetProperty("folder", out JsonElement folderElement) ? folderElement.GetString() ?? "" : "";
                bool enabled = doc.RootElement.TryGetProperty("enabled", out JsonElement enabledElement) && enabledElement.GetBoolean();
                PluginOperationResult result;
                lock (_pluginGate)
                {
                    PluginCatalogResult catalog = PluginCatalog.Scan(null, PluginTrust.Load(PluginTrust.DefaultManifestPath));
                    InstalledPlugin? plugin = catalog.Plugins.FirstOrDefault(x => x.FolderName.Equals(folder, StringComparison.OrdinalIgnoreCase));
                    result = plugin is null
                        ? new PluginOperationResult(false, $"找不到插件：{folder}")
                        : PluginCatalog.SetEnabled(plugin, enabled);
                }
                Log($"切换插件 {folder} enabled={enabled} success={result.Success} error={result.Error}");
                var status = BuildStatus();
                status["operation"] = new Dictionary<string, object?> { ["success"] = result.Success, ["error"] = result.Error };
                return status;
            }
            if (method == "POST" && path == "/api/plugins/options")
            {
                using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                string folder = doc.RootElement.TryGetProperty("folder", out JsonElement folderElement) ? folderElement.GetString() ?? "" : "";
                var updates = new List<PluginOptionUpdate>();
                if (doc.RootElement.TryGetProperty("updates", out JsonElement updatesElement) && updatesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in updatesElement.EnumerateArray())
                    {
                        string section = item.TryGetProperty("section", out JsonElement s) ? s.GetString() ?? "" : "";
                        string key = item.TryGetProperty("key", out JsonElement k) ? k.GetString() ?? "" : "";
                        string value = item.TryGetProperty("value", out JsonElement v) ? v.GetString() ?? "" : "";
                        updates.Add(new PluginOptionUpdate(section, key, value));
                    }
                }
                PluginOperationResult result;
                lock (_pluginGate)
                {
                    PluginCatalogResult catalog = PluginCatalog.Scan(null, PluginTrust.Load(PluginTrust.DefaultManifestPath));
                    InstalledPlugin? plugin = catalog.Plugins.FirstOrDefault(x => x.FolderName.Equals(folder, StringComparison.OrdinalIgnoreCase));
                    if (plugin is null)
                    {
                        result = new PluginOperationResult(false, $"找不到插件：{folder}");
                    }
                    else
                    {
                        try
                        {
                            PluginConfigDocument config = PluginConfigDocument.Load(plugin.ConfigPath);
                            config.Save(updates);
                            result = new PluginOperationResult(true);
                        }
                        catch (Exception ex) when (ex is PluginConfigException or IOException or UnauthorizedAccessException)
                        {
                            result = new PluginOperationResult(false, ex.Message);
                        }
                    }
                }
                Log($"保存插件设置 {folder} updates={updates.Count} success={result.Success} error={result.Error}");
                var status = BuildStatus();
                status["operation"] = new Dictionary<string, object?> { ["success"] = result.Success, ["error"] = result.Error };
                return status;
            }
            if (method == "POST" && path == "/api/open-directory")
            {
                string directory = PluginCatalog.ResolveRootPath(null);
                if (!Directory.Exists(directory))
                {
                    return new Dictionary<string, object?> { ["ok"] = false, ["opened"] = false, ["error"] = $"插件目录不存在：{directory}" };
                }
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                        Arguments = $"\"{directory.TrimEnd(Path.DirectorySeparatorChar)}\"",
                        UseShellExecute = true,
                        WorkingDirectory = directory,
                        WindowStyle = ProcessWindowStyle.Normal,
                    };
                    using Process? opened = Process.Start(startInfo);
                    if (opened is null)
                    {
                        return new Dictionary<string, object?> { ["ok"] = false, ["opened"] = false, ["error"] = "系统没有启动资源管理器。" };
                    }
                    Log($"打开插件目录：{directory}");
                    return new Dictionary<string, object?> { ["ok"] = true, ["opened"] = true, ["path"] = directory };
                }
                catch (Exception ex)
                {
                    Log($"打开插件目录失败：{directory}; {ex.Message}");
                    return new Dictionary<string, object?> { ["ok"] = false, ["opened"] = false, ["error"] = ex.Message };
                }
            }
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"未知接口：{method} {path}" };
        }
        catch (Exception ex)
        {
            Log($"接口 {path} 异常：{ex}");
            return new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    private Dictionary<string, object?> BuildStatus()
    {
        AbyssLauncherSettings settings = ReloadSettings();
        bool enabled = settings.Enabled;
        AbyssInjectionAttempt? last = ReadLastInjection();
        string? gameExecutable = AbyssLaunchBroker.LocateGameExecutable();
        string gameVersion = PluginGameVersionGuard.ReadGameVersion(gameExecutable is null ? null : Path.GetDirectoryName(gameExecutable));
        PluginTrustManifest? trustManifest = PluginTrust.Load(PluginTrust.DefaultManifestPath);
        PluginCatalogResult rawCatalog = PluginCatalog.Scan(null, trustManifest, gameVersion: gameVersion, ignoreGameVersionRestriction: false);
        bool ignoreGameVersionRestriction = PluginGameVersionIgnoreState.IsEffective(
            settings.IgnoreGameVersionRestriction,
            settings.IgnoreGameVersionRestrictionVersion,
            settings.IgnoreGameVersionRestrictionForMain,
            gameVersion,
            rawCatalog);
        bool wasIgnoring = settings.IgnoreGameVersionRestriction;
        if (wasIgnoring != ignoreGameVersionRestriction
            || (!ignoreGameVersionRestriction && (settings.IgnoreGameVersionRestrictionVersion is not null || settings.IgnoreGameVersionRestrictionForMain)))
        {
            settings.IgnoreGameVersionRestriction = ignoreGameVersionRestriction;
            if (!ignoreGameVersionRestriction)
            {
                settings.IgnoreGameVersionRestrictionVersion = null;
                settings.IgnoreGameVersionRestrictionForMain = false;
            }
            PluginLocation.SaveSettings(settings);
            lock (_gate)
            {
                _settings = settings;
            }
            if (wasIgnoring && !ignoreGameVersionRestriction)
            {
                Log($"忽略游戏版本限制已自动退出：游戏版本={gameVersion}；主插件已适配={!rawCatalog.IsMainVersionMismatch}；仍有第三方未适配={rawCatalog.HasThirdPartyVersionMismatch}");
            }
        }
        PluginCatalogResult catalog = ignoreGameVersionRestriction
            ? PluginCatalog.Scan(null, trustManifest, gameVersion: gameVersion, ignoreGameVersionRestriction: true)
            : rawCatalog;
        PluginLaunchPlan launchPlan = PluginCatalog.BuildLaunchPlan(null, gameVersion, ignoreGameVersionRestriction);
        bool usable = launchPlan.Success;
        var status = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["service"] = "abyss-settings-agent",
            ["role"] = "settings-only",
            ["version"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.1.7.0",
            ["pid"] = Environment.ProcessId,
            ["enabled"] = enabled,
            ["ignoreGameVersionRestriction"] = settings.IgnoreGameVersionRestriction,
            ["gameVersion"] = gameVersion,
            ["attemptCount"] = last is null ? 0 : 1,
            ["lastInjection"] = last,
            ["trustManifestAvailable"] = PluginTrust.Load(PluginTrust.DefaultManifestPath) is not null,
            ["userTrustOverridesAvailable"] = PluginTrustOverrideStore.LoadDefault() is not null,
            ["pluginsRoot"] = catalog.RootPath,
            ["catalogError"] = catalog.Error,
            ["usable"] = usable,
            ["isVersionUpdateMode"] = catalog.IsVersionUpdateMode,
            ["hasThirdPartyVersionMismatch"] = rawCatalog.HasThirdPartyVersionMismatch,
            ["showGameVersionUpdateNotice"] = rawCatalog.IsMainVersionMismatch && !ignoreGameVersionRestriction,
            ["showIgnoreGameVersionRestriction"] = catalog.ShowIgnoreGameVersionRestriction,
            ["showLightweightPlugin"] = catalog.ShowLightweightPlugin,
            ["showThirdPartyPlugins"] = catalog.ShowThirdPartyPlugins,
            ["gameVersionBlocked"] = catalog.IsMainBlockedByGameVersion && !usable,
            ["gameVersionBlockMessage"] = catalog.IsMainBlockedByGameVersion && !usable ? (launchPlan.Error ?? catalog.MainPlugin?.GameVersionStatus?.BlockMessage) : catalog.MainPlugin?.GameVersionStatus?.BlockMessage,
            ["gameVersionFallback"] = catalog.IsMainBlockedByGameVersion && usable ? (catalog.LightweightPlugin?.DisplayName ?? PluginCatalog.LightweightDisplayName) : null,
            ["launchPlanError"] = launchPlan.Error,
            ["plugins"] = catalog.Plugins.Select(p => new Dictionary<string, object?>
            {
                ["folderName"] = p.FolderName,
                ["displayName"] = p.DisplayName,
                ["description"] = p.Description,
                ["developer"] = p.Developer,
                ["version"] = p.Version,
                ["gameVersion"] = p.GameVersion,
                ["gameVersionBlocked"] = p.GameVersionStatus?.IsBlocked == true,
                ["gameVersionBlockMessage"] = p.GameVersionStatus?.BlockMessage,
                ["isMain"] = p.IsMain,
                ["isLightweight"] = p.IsLightweight,
                ["isEnabled"] = p.IsEnabled,
                ["isValid"] = p.IsValid,
                ["isTrusted"] = p.IsTrusted,
                ["isManifestTrusted"] = p.IsManifestTrusted,
                ["isUserTrusted"] = p.IsUserTrusted,
                ["isDefaultTrusted"] = p.IsDefaultTrusted,
                ["canToggleTrust"] = p.CanToggleTrust,
                ["trustSource"] = p.TrustSource.ToString(),
                ["sha256"] = p.Sha256,
                ["trustError"] = p.TrustError,
                ["error"] = p.Error,
                ["options"] = p.Options.Select(o => new Dictionary<string, object?>
                {
                    ["section"] = o.Section,
                    ["key"] = o.Key,
                    ["displayName"] = o.DisplayName,
                    ["kind"] = o.Kind.ToString(),
                    ["value"] = o.Value,
                    ["help"] = o.Help,
                }).ToArray(),
            }).ToArray(),
        };
        return status;
    }

    private AbyssInjectionAttempt? ReadLastInjection()
    {
        try
        {
            string path = Path.Combine(_root, "run", "last-injection.json");
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<AbyssInjectionAttempt>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
            {
                return i;
            }
        }
        return -1;
    }

    private static Task WriteRejectedAsync(NetworkStream stream, string? origin, string error)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["ok"] = false, ["error"] = error }, JsonOptions);
        return WriteResponseAsync(stream, 403, "Forbidden", payload, origin);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string reason, byte[] payload, string? origin = null)
    {
        var builder = new StringBuilder();
        builder.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        builder.Append("Content-Type: application/json; charset=utf-8\r\n");
        builder.Append($"Content-Length: {payload.Length}\r\n");
        LocalHttpSecurity.AppendResponseHeaders(builder, origin, Port);
        builder.Append("Cache-Control: no-store\r\n");
        builder.Append("Connection: close\r\n\r\n");
        byte[] header = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(header);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload);
        }
        await stream.FlushAsync();
    }

    private void Log(string message)
    {
        try
        {
            lock (_logGate)
            {
                FileInfo info = new(LogPath);
                if (info.Exists && info.Length > 1024 * 1024)
                {
                    string old = LogPath + ".old";
                    File.Move(LogPath, old, overwrite: true);
                }
                File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\r\n", new UTF8Encoding(false));
            }
        }
        catch (Exception)
        {
        }
    }
}
