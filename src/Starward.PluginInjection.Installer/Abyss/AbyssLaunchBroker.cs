using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Starward.PluginInjection;
using Starward.PluginInjection.Installer;

namespace Starward.PluginInjection.Installer.Abyss;

internal sealed class AbyssLaunchBroker
{
    public const int Port = 38272;

    private const string MutexName = "Local\\AbyssLauncher.LaunchBroker";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();

    private readonly object _logGate = new();

    private readonly string _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AbyssLauncher");

    private readonly ManualResetEventSlim _launchRequested = new(false);

    private TcpListener? _listener;

    private volatile bool _stopRequested;

    private string _state = "starting";

    private string _message = "正在准备挂起启动助手…";

    private string _sessionId = Guid.NewGuid().ToString("N");

    private string? _gameExecutable;

    private DateTimeOffset _armedAt;

    private int _targetPid;

    private AbyssInjectionAttempt? _attempt;

    public static int Run()
    {
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            return 0;
        }
        return new AbyssLaunchBroker().RunAsync().GetAwaiter().GetResult();
    }

    private string LogPath => Path.Combine(_root, "logs", "launch-broker.log");

    private string ResultPath => Path.Combine(_root, "run", "last-injection.json");

    private async Task<int> RunAsync()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(ResultPath)!);
        var listener = new TcpListener(IPAddress.Loopback, Port);
        _listener = listener;
        try
        {
            listener.Start(16);
        }
        catch (Exception ex)
        {
            Log($"端口 {Port} 监听失败：{ex.Message}");
            return 1;
        }
        Log($"挂起启动助手启动，pid={Environment.ProcessId}");
        _ = Task.Run(ArmAndLaunchAsync);
        try
        {
            while (!_stopRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromMilliseconds(120));
                }
                catch (TimeoutException)
                {
                    continue;
                }
                catch (Exception) when (_stopRequested)
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }
        finally
        {
            try { listener.Stop(); } catch (Exception) { }
            Log($"挂起启动助手退出，pid={Environment.ProcessId}，state={_state}");
        }
        return 0;
    }

    private async Task ArmAndLaunchAsync()
    {
        try
        {
            AbyssLauncherSettings settings = PluginLocation.LoadSettings();
            if (!settings.Enabled)
            {
                await FinishAsync("disabled", "插件注入总开关已关闭，本次由官方启动器正常启动。", null);
                return;
            }
            string? executable = LocateGameExecutable();
            if (executable is null || !SignedImageVerifier.IsTrustedGameExecutable(executable))
            {
                var failed = new AbyssInjectionAttempt { Time = DateTimeOffset.Now, Success = false, Error = "未找到可由挂起助手启动的、具有有效 miHoYo/HoYoverse 签名的原神可执行文件。" };
                WriteResult(failed);
                await FinishAsync("failed", failed.Error!, failed);
                return;
            }
            string gameVersion = PluginGameVersionGuard.ReadGameVersion(Path.GetDirectoryName(executable));
            PluginTrustManifest? trustManifest = PluginTrust.Load(PluginTrust.DefaultManifestPath);
            PluginCatalogResult rawCatalog = PluginCatalog.Scan(null, trustManifest, gameVersion: gameVersion);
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
                if (wasIgnoring && !ignoreGameVersionRestriction)
                {
                    Log($"忽略游戏版本限制已自动退出：游戏版本={gameVersion}；主插件已适配={!rawCatalog.IsMainVersionMismatch}；仍有第三方未适配={rawCatalog.HasThirdPartyVersionMismatch}");
                }
            }
            PluginLaunchPlan plan = PluginCatalog.BuildLaunchPlan(null, gameVersion, ignoreGameVersionRestriction);
            if (!plan.Success)
            {
                var failed = new AbyssInjectionAttempt { Time = DateTimeOffset.Now, Success = false, Error = plan.Error };
                WriteResult(failed);
                await FinishAsync("failed", plan.Error ?? "插件预检失败。", failed);
                return;
            }
            lock (_gate)
            {
                _gameExecutable = executable;
                _armedAt = DateTimeOffset.UtcNow;
                _state = "armed";
                _message = $"已就绪：将挂起创建原神，注入 {plan.DllPaths.Count} 个受信任插件后恢复主线程。";
            }
            Log($"已进入 armed：game={executable} dlls={string.Join(",", plan.DllPaths.Select(Path.GetFileName))}");
            if (!_launchRequested.Wait(15000))
            {
                var expired = new AbyssInjectionAttempt { Time = DateTimeOffset.Now, Success = false, Error = "等待启动请求超时，本次未启动游戏。" };
                WriteResult(expired);
                await FinishAsync("expired", expired.Error!, expired);
                return;
            }
            lock (_gate)
            {
                if (_state != "armed")
                {
                    return;
                }
                _state = "launching";
                _message = "正在挂起创建原神并注入插件…";
            }
            string arguments = $" login_trace_id={Guid.NewGuid():D}";
            string directory = Path.GetDirectoryName(executable)!;
            Log($"开始挂起启动：exe={executable} args={arguments.Trim()}");
            AbyssInjectionAttempt attempt = AbyssSuspendedInjector.LaunchAndInject(executable, arguments, directory, plan.DllPaths, plan.Entries.Select(x => x.Sha256).ToList());
            lock (_gate)
            {
                _targetPid = attempt.ProcessId;
                _attempt = attempt;
            }
            WriteResult(attempt);
            await FinishAsync(attempt.Success ? "succeeded" : "failed", attempt.Success ? "挂起注入完成，已恢复原神主线程。" : attempt.Error ?? "挂起启动失败。", attempt);
        }
        catch (Exception ex)
        {
            Log($"挂起启动助手异常：{ex}");
            var failed = new AbyssInjectionAttempt { Time = DateTimeOffset.Now, Success = false, Error = $"启动助手异常：{ex.Message}" };
            WriteResult(failed);
            await FinishAsync("failed", failed.Error!, failed);
        }
    }

    private async Task FinishAsync(string state, string message, AbyssInjectionAttempt? attempt)
    {
        lock (_gate)
        {
            _state = state;
            _message = message;
            _attempt = attempt;
        }
        if (attempt is not null)
        {
            Log(attempt.Success
                ? $"挂起注入成功：pid={attempt.ProcessId} loaded={string.Join(",", attempt.LoadedDlls)}"
                : $"挂起注入失败：pid={attempt.ProcessId} error={attempt.Error} failed={attempt.FailedDll}");
        }
        await Task.Delay(1200);
        _stopRequested = true;
        try { _listener?.Stop(); } catch (Exception) { }
    }

    internal static string? LocateGameExecutable()
    {
        var candidates = new List<string>();
        try
        {
            using RegistryKey? baseKey = Registry.CurrentUser.OpenSubKey(@"Software\miHoYo\HYP\1_1");
            if (baseKey is not null)
            {
                foreach (string name in baseKey.GetSubKeyNames())
                {
                    using RegistryKey? gameKey = baseKey.OpenSubKey(name);
                    if (gameKey?.GetValue("GameInstallPath") is string installPath && !string.IsNullOrWhiteSpace(installPath))
                    {
                        candidates.Add(Path.Combine(installPath, "YuanShen.exe"));
                        candidates.Add(Path.Combine(installPath, "GenshinImpact.exe"));
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.Add(Path.Combine(programFiles, "miHoYo Game", "YS", "YuanShen.exe"));
        candidates.Add(Path.Combine(programFiles, "Genshin Impact Game", "YuanShen.exe"));
        candidates.Add(Path.Combine(programFiles, "Genshin Impact Game", "GenshinImpact.exe"));
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(candidate) && Path.GetFileName(candidate).StartsWith("YuanShen", StringComparison.OrdinalIgnoreCase) || File.Exists(candidate) && Path.GetFileName(candidate).Equals("GenshinImpact.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (Exception)
            {
            }
        }
        return null;
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                using NetworkStream stream = client.GetStream();
                byte[] request = await LocalHttpRequestReader.ReadAsync(stream, TimeSpan.FromSeconds(5));
                int headerEnd = FindHeaderEnd(request);
                if (headerEnd < 0)
                {
                    return;
                }
                string[] lines = Encoding.ASCII.GetString(request, 0, headerEnd).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    return;
                }
                string method = requestLine[0].ToUpperInvariant();
                string path = requestLine[1].Split('?')[0];
                string? host = LocalHttpSecurity.GetHeader(lines, "Host");
                string? origin = LocalHttpSecurity.GetHeader(lines, "Origin");
                string? rawContentLength = LocalHttpSecurity.GetHeader(lines, "Content-Length");
                if (rawContentLength is not null
                    && (!int.TryParse(rawContentLength, out int declaredLength)
                        || declaredLength < 0
                        || declaredLength > LocalHttpRequestReader.MaxRequestBytes))
                {
                    await WriteResponseAsync(stream, 413, "Payload Too Large", JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "请求体过大或长度无效。" }, JsonOptions), origin);
                    return;
                }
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
                }
                else if (!LocalHttpSecurity.IsAllowedOrigin(origin, Port))
                {
                    await WriteRejectedAsync(stream, origin, "请求来源不受信任。");
                }
                else if (method == "GET" && path == "/api/launcher/status")
                {
                    await WriteResponseAsync(stream, 200, "OK", JsonSerializer.SerializeToUtf8Bytes(BuildStatus(), JsonOptions), origin);
                }
                else if (method == "POST" && path == "/api/launcher/launch")
                {
                    if (!LocalHttpSecurity.IsAllowedWrite(origin, LocalHttpSecurity.GetHeader(lines, "Content-Type"), LocalHttpSecurity.GetHeader(lines, LocalHttpSecurity.ClientHeaderName), Port))
                    {
                        await WriteRejectedAsync(stream, origin, "写请求缺少受信任的客户端标识或 JSON 类型。");
                        return;
                    }
                    bool accepted;
                    string message;
                    lock (_gate)
                    {
                        accepted = _state == "armed";
                        message = accepted ? "挂起启动请求已接受。" : _message;
                        if (accepted)
                        {
                            _launchRequested.Set();
                        }
                    }
                    await WriteResponseAsync(stream, 200, "OK", JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["ok"] = accepted, ["accepted"] = accepted, ["message"] = message }, JsonOptions), origin);
                }
                else
                {
                    await WriteResponseAsync(stream, 404, "Not Found", JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "挂起启动助手只提供状态查询与启动请求。" }, JsonOptions), origin);
                }
            }
            catch (Exception ex)
            {
                Log($"处理请求失败：{ex.Message}");
            }
        }
    }

    private Dictionary<string, object?> BuildStatus()
    {
        lock (_gate)
        {
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["service"] = "abyss-suspended-launch-broker",
                ["role"] = "launch-and-inject",
                ["mode"] = "suspended-takeover",
                ["sessionId"] = _sessionId,
                ["pid"] = Environment.ProcessId,
                ["state"] = _state,
                ["armed"] = _state == "armed",
                ["message"] = _message,
                ["armedAt"] = _armedAt == default ? null : _armedAt,
                ["gameExecutable"] = _gameExecutable,
                ["gameVersion"] = _gameExecutable is null ? null : PluginGameVersionGuard.ReadGameVersion(Path.GetDirectoryName(_gameExecutable)),
                ["targetPid"] = _targetPid == 0 ? null : _targetPid,
                ["result"] = _attempt,
            };
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data) => data.IndexOf("\r\n\r\n"u8);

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
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()));
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload);
        }
        await stream.FlushAsync();
    }

    private void WriteResult(AbyssInjectionAttempt attempt)
    {
        try
        {
            string temp = ResultPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(attempt, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, ResultPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log($"写入启动结果失败：{ex.Message}");
        }
    }

    private void Log(string message)
    {
        try
        {
            lock (_logGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}", new UTF8Encoding(false));
            }
        }
        catch (Exception)
        {
        }
    }
}
