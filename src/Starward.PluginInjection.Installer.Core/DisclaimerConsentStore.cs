using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Starward.PluginInjection.Installer;

internal sealed class DisclaimerConsentRecord
{
    public int SchemaVersion { get; set; }

    public string AcceptedTermsFingerprint { get; set; } = "";

    public DateTimeOffset AcceptedAtUtc { get; set; }
}

public sealed class DisclaimerConsentStore
{
    private const int CurrentSchemaVersion = 1;

    private const int WriteAttempts = 3;

    private static readonly TimeSpan StaleTempAge = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, object> PathLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync;

    public DisclaimerConsentStore(string? filePath = null)
    {
        FilePath = Path.GetFullPath(filePath ?? DefaultPath);
        _sync = PathLocks.GetOrAdd(FilePath, _ => new object());
    }

    public string FilePath { get; }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AbyssLauncher",
        "installer",
        "disclaimer-consent.json");

    public static string ComputeTermsFingerprint(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public bool HasAccepted(string termsFingerprint)
    {
        if (string.IsNullOrWhiteSpace(termsFingerprint))
        {
            return false;
        }
        lock (_sync)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return false;
                }
                DisclaimerConsentRecord? record = JsonSerializer.Deserialize<DisclaimerConsentRecord>(File.ReadAllText(FilePath));
                return record is not null
                    && record.SchemaVersion == CurrentSchemaVersion
                    && string.Equals(record.AcceptedTermsFingerprint, termsFingerprint, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public bool TryAccept(string termsFingerprint)
    {
        return TryAccept(termsFingerprint, out _);
    }

    public bool TryAccept(string termsFingerprint, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(termsFingerprint))
        {
            error = "免责声明指纹无效。";
            return false;
        }
        lock (_sync)
        {
            string? directory = null;
            try
            {
                directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                    CleanupStaleTemps(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = $"无法准备同意记录目录：{ex.Message}";
                WriteFailureDiagnostic(error);
                return false;
            }

            var record = new DisclaimerConsentRecord
            {
                SchemaVersion = CurrentSchemaVersion,
                AcceptedTermsFingerprint = termsFingerprint,
                AcceptedAtUtc = DateTimeOffset.UtcNow,
            };
            string json = JsonSerializer.Serialize(record);
            Exception? lastError = null;
            for (int attempt = 1; attempt <= WriteAttempts; attempt++)
            {
                string? temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, json, new UTF8Encoding(false));
                    File.Move(temp, FilePath, overwrite: true);
                    temp = null;
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastError = ex;
                    TryDelete(temp);
                    temp = null;
                    if (attempt < WriteAttempts)
                    {
                        Thread.Sleep(25 * attempt);
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    TryDelete(temp);
                    break;
                }
            }
            error = $"无法保存同意记录：{lastError?.Message ?? "未知错误"}";
            WriteFailureDiagnostic(error);
            return false;
        }
    }

    private void CleanupStaleTemps(string directory)
    {
        try
        {
            DateTime cutoff = DateTime.UtcNow - StaleTempAge;
            foreach (string file in Directory.EnumerateFiles(directory, Path.GetFileName(FilePath) + ".*.tmp"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private void WriteFailureDiagnostic(string message)
    {
        try
        {
            File.AppendAllText(FilePath + ".error.log", $"{DateTimeOffset.UtcNow:O} {message}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch (Exception)
        {
        }
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }
        try { File.Delete(path); } catch (Exception) { }
    }
}
