using System.Text;

namespace Starward.PluginInjection.Installer;

public static class LocalHttpSecurity
{
    public const string ClientHeaderName = "X-Abyss-Client";

    public static string? GetHeader(string[] lines, string name)
    {
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }
        return null;
    }

    public static bool IsAllowedHost(string? host, int port)
    {
        return string.Equals(host, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAllowedOrigin(string? origin, int port)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }
        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }
        if (uri.IsLoopback)
        {
            return string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) && uri.Port == port;
        }
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        string host = uri.IdnHost.ToLowerInvariant();
        return IsOfficialDomain(host, "mihoyo.com")
            || IsOfficialDomain(host, "hoyoverse.com")
            || IsOfficialDomain(host, "cognosphere.tech");
    }

    public static bool IsAllowedWrite(string? origin, string? contentType, string? clientHeader, int port)
    {
        if (!IsAllowedOrigin(origin, port))
        {
            return false;
        }
        if (!string.Equals(clientHeader, "1", StringComparison.Ordinal))
        {
            return false;
        }
        string mediaType = (contentType ?? "").Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    public static void AppendResponseHeaders(StringBuilder builder, string? origin, int port)
    {
        if (!string.IsNullOrEmpty(origin) && IsAllowedOrigin(origin, port))
        {
            builder.Append($"Access-Control-Allow-Origin: {origin}\r\n");
            builder.Append("Vary: Origin\r\n");
            builder.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            builder.Append("Access-Control-Allow-Headers: Content-Type, Accept, X-Abyss-Client\r\n");
            builder.Append("Access-Control-Allow-Private-Network: true\r\n");
            builder.Append("Access-Control-Max-Age: 600\r\n");
        }
    }

    public static bool IsAllowedPreflight(string? host, string? origin, int port)
    {
        return IsAllowedHost(host, port) && !string.IsNullOrEmpty(origin) && IsAllowedOrigin(origin, port);
    }

    private static bool IsOfficialDomain(string host, string domain)
    {
        return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }
}
