using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary>
/// Runs curl-impersonate as a process (argument list, no shell) to reproduce Chrome's TLS/HTTP2 fingerprint.
/// Headers go to a temp file (<c>-D</c>), the body to another (<c>-o</c>), status and final URL to stdout (<c>-w</c>).
/// </summary>
internal sealed class CurlImpersonateClient(Func<ProviderHttpOptions> options, ILogger logger)
{
    private int _missingBinaryLogged;

    /// <summary>Full path of the binary, or null when impersonation is off or the binary is missing (logged once).</summary>
    public string? ResolveBinary()
    {
        var configured = options().ImpersonateBinary?.Trim();
        var found = string.IsNullOrEmpty(configured) ? null : Executable.Find(configured);
        if (found is null && Interlocked.Exchange(ref _missingBinaryLogged, 1) == 0)
            logger.LogWarning("curl-impersonate binary '{Binary}' not available; TLS impersonation is off", configured);
        return found;
    }

    public async Task<ProviderHttpResponse> SendAsync(
        string binary, ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var files = new TempFiles();
        try
        {
            var arguments = BuildArguments(binary, request, headers, timeout, files.Headers, files.Body);
            var (exitCode, stdout, stderr) = await RunAsync(binary, arguments, request.Body, cancellationToken);
            return exitCode == 0
                ? await ReadResponseAsync(stdout, files, request.Url, cancellationToken)
                : Failed(string.IsNullOrWhiteSpace(stderr) ? $"curl-impersonate exit code {exitCode}" : stderr.Trim());
        }
        catch (Win32Exception ex)
        {
            return Failed($"curl-impersonate could not be started: {ex.Message}");
        }
    }

    internal IReadOnlyList<string> BuildArguments(
        string binary, ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout, string headerFile, string bodyFile)
    {
        var args = new List<string>();
        var target = CurlTarget(binary, options().ImpersonateTarget);
        // Wrapper scripts (curl_chrome131…) already pick the target.
        if (!IsWrapperScript(binary) && !string.IsNullOrWhiteSpace(target))
            args.AddRange(["--impersonate", target]);

        args.AddRange(["--silent", "--show-error", "--location", "--max-redirs", "10", "--compressed"]);
        args.AddRange(["--max-time", Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds)).ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["--request", request.Method.Method]);
        foreach (var (name, value) in headers.Where(h => !IsLeftToImpersonation(request, h.Key)))
            args.AddRange(["--header", $"{name}: {value}"]);

        if (request.Body is not null)
        {
            if (request.ContentType is not null)
                args.AddRange(["--header", $"Content-Type: {request.ContentType}"]);
            args.AddRange(["--data-binary", "@-"]);
        }

        args.AddRange(["--dump-header", headerFile, "--output", bodyFile, "--write-out", CurlOutput.WriteOutFormat, request.Url.AbsoluteUri]);
        return args;
    }

    /// <summary>
    /// curl-impersonate only knows versioned targets ("chrome142"); a family name as yt-dlp takes it ("chrome")
    /// becomes the newest version that has a wrapper script (curl_chrome142) next to the binary.
    /// </summary>
    internal static string? CurlTarget(string binary, string? target)
    {
        target = target?.Trim();
        var directory = Path.GetDirectoryName(binary);
        if (string.IsNullOrEmpty(target) || char.IsAsciiDigit(target[^1]) || !Directory.Exists(directory))
            return target;

        var prefix = "curl_" + target;
        var newest = Directory.EnumerateFiles(directory, prefix + "*")
            .Select(path => Path.GetFileName(path)[prefix.Length..])
            .Select(version => int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : (int?)null)
            .Max();
        return newest is null ? target : target + newest.Value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsWrapperScript(string binary) => Path.GetFileName(binary).StartsWith("curl_", StringComparison.OrdinalIgnoreCase);

    // The impersonated browser brings its own UA and client hints unless the provider set one explicitly.
    private static bool IsLeftToImpersonation(ProviderHttpRequest request, string header) =>
        BrowserHeaders.IdentityHeaders.Contains(header)
        && request.Headers?.Keys.Any(k => k.Equals(header, StringComparison.OrdinalIgnoreCase)) != true;

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string binary, IReadOnlyList<string> arguments, string? stdin, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new Win32Exception("process did not start");
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    private async Task<ProviderHttpResponse> ReadResponseAsync(string stdout, TempFiles files, Uri requestUrl, CancellationToken cancellationToken)
    {
        var (status, finalUrl) = CurlOutput.ParseWriteOut(stdout);
        var (_, headers) = CurlOutput.ParseHeaderDump(await files.ReadHeadersAsync(cancellationToken));
        var body = ResponseBody.Decode(await files.ReadBodyAsync(cancellationToken), options().MaxResponseBytes);
        return new ProviderHttpResponse
        {
            StatusCode = status,
            Body = body,
            Headers = headers,
            FinalUrl = finalUrl ?? requestUrl,
            Impersonated = true,
            LooksBlocked = ChallengeDetector.IsChallenge(status, headers, body),
        };
    }

    private static ProviderHttpResponse Failed(string error) => new() { Error = error, Impersonated = true };

    private sealed class TempFiles : IDisposable
    {
        public string Headers { get; } = Path.Combine(Path.GetTempPath(), $"reelay-curl-{Guid.NewGuid():N}.h");
        public string Body { get; } = Path.Combine(Path.GetTempPath(), $"reelay-curl-{Guid.NewGuid():N}.b");

        public async Task<string> ReadHeadersAsync(CancellationToken ct) => File.Exists(Headers) ? await File.ReadAllTextAsync(Headers, ct) : string.Empty;

        public async Task<byte[]> ReadBodyAsync(CancellationToken ct) => File.Exists(Body) ? await File.ReadAllBytesAsync(Body, ct) : [];

        public void Dispose()
        {
            TryDelete(Headers);
            TryDelete(Body);
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
