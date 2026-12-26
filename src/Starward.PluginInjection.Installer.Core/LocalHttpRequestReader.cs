using System.Text;

namespace Starward.PluginInjection.Installer;

public static class LocalHttpRequestReader
{
    public const int MaxRequestBytes = 64 * 1024;

    public static async Task<byte[]> ReadAsync(Stream stream, TimeSpan timeout, int maxBytes = MaxRequestBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }
        using var memory = new MemoryStream();
        byte[] buffer = new byte[4096];
        using var timeoutSource = new CancellationTokenSource(timeout);
        int headerEnd = -1;
        int contentLength = 0;
        while (memory.Length < maxBytes)
        {
            int toRead = Math.Min(buffer.Length, maxBytes - (int)memory.Length);
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, toRead), timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (read <= 0)
            {
                break;
            }
            memory.Write(buffer, 0, read);
            byte[] current = memory.GetBuffer();
            int length = (int)memory.Length;
            if (headerEnd < 0)
            {
                headerEnd = FindHeaderEnd(current.AsSpan(0, length));
                if (headerEnd >= 0)
                {
                    string headers = Encoding.ASCII.GetString(current, 0, headerEnd);
                    foreach (string line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
                    {
                        int colon = line.IndexOf(':');
                        if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line[(colon + 1)..].Trim(), out contentLength);
                        }
                    }
                }
            }
            if (headerEnd >= 0 && (contentLength < 0 || contentLength > maxBytes))
            {
                break;
            }
            if (headerEnd >= 0 && length >= headerEnd + 4 + contentLength)
            {
                break;
            }
        }
        return memory.ToArray();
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
}
