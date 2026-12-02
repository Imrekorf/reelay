using System.Text;

namespace Reelay.Providers.Http;

/// <summary>Reads a response body as text, capped so a mistaken video URL never gets downloaded whole.</summary>
internal static class ResponseBody
{
    public static async Task<string> ReadAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var bytes = await ReadCappedAsync(stream, maxBytes, cancellationToken);
        return EncodingOf(content).GetString(bytes);
    }

    public static string Decode(byte[] bytes, int maxBytes) => Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, maxBytes));

    private static async Task<byte[]> ReadCappedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length < maxBytes && (read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            buffer.Write(chunk, 0, (int)Math.Min(read, maxBytes - buffer.Length));
        return buffer.ToArray();
    }

    private static Encoding EncodingOf(HttpContent content)
    {
        var charset = content.Headers.ContentType?.CharSet?.Trim('"');
        try
        {
            return string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }
}
