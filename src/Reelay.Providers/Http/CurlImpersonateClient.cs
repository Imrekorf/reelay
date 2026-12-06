using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reelay.Providers.Abstractions;

namespace Reelay.Providers.Http;

/// <summary>
/// Runs curl-impersonate as a process (argument list, no shell) to reproduce Chrome's TLS/HTTP2 fingerprint.
/// Headers go to a temp file (<c>-D</c>), the body to another (<c>-o</c>), status and final URL to stdout (<c>-w</c>).
/// Redirects are followed here, not by curl, so every hop is checked by <see cref="NetworkGuard"/> and pinned to
/// the checked addresses (<c>--resolve</c>).
/// </summary>
internal sealed class CurlImpersonateClient(Func<ProviderHttpOptions> options, NetworkGuard network, ILogger logger)
{
    private const int MaxRedirects = 10;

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
        var deadline = Stopwatch.StartNew();
        for (var redirects = 0; ; redirects++)
        {
            var remaining = timeout - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return Failed($"timeout after {timeout.TotalSeconds:0.#}s");

            var response = await SendHopAsync(binary, request, headers, remaining, cancellationToken);
            if (response.Error is not null || RedirectTarget(response, request.Url) is not { } next)
                return response;
            if (redirects == MaxRedirects)
                return Failed($"more than {MaxRedirects} redirects");

            if (!next.Host.Equals(request.Url.Host, StringComparison.OrdinalIgnoreCase))
                headers = headers.Where(h => !h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).ToList();
            request = Redirected(request, next, response.StatusCode);
        }
    }

    private async Task<ProviderHttpResponse> SendHopAsync(
        string binary, ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await network.AllowedAddressesAsync(request.Url.Host, cancellationToken);
        }
        catch (SocketException ex)
        {
            return Failed($"DNS: {ex.Message}");
        }
        if (addresses.Length == 0)
            return Failed(NetworkGuard.BlockedMessage(request.Url.Host));

        using var files = new TempFiles();
        try
        {
            var arguments = BuildArguments(binary, request, headers, timeout, addresses, files.Headers, files.Body);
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
        string binary, ProviderHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> headers, TimeSpan timeout,
        IReadOnlyList<IPAddress> addresses, string headerFile, string bodyFile)
    {
        var args = new List<string>();
        var target = CurlTarget(binary, options().ImpersonateTarget);
        // Wrapper scripts (curl_chrome131…) already pick the target.
        if (!IsWrapperScript(binary) && !string.IsNullOrWhiteSpace(target))
            args.AddRange(["--impersonate", target]);

        args.AddRange(["--silent", "--show-error", "--compressed", "--proto", "=http,https"]);
        if (request.Url.HostNameType == UriHostNameType.Dns && addresses.Count > 0)
            args.AddRange(["--resolve", PinnedResolve(request.Url, addresses)]);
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

    // host:port:addr1,[v6addr]: curl connects only to the addresses NetworkGuard checked (no second DNS lookup).
    private static string PinnedResolve(Uri url, IReadOnlyList<IPAddress> addresses) =>
        $"{url.IdnHost}:{url.Port}:{string.Join(',', addresses.Select(a => a.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{a}]" : a.ToString()))}";

    private static Uri? RedirectTarget(ProviderHttpResponse response, Uri current) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308
        && response.Headers.TryGetValue("Location", out var location)
        && Uri.TryCreate(current, location, out var next)
        && ProviderHttp.IsWebUrl(next)
            ? next
            : null;

    // As curl --location does: 303 (except HEAD) and 301/302 after POST continue as GET without body.
    private static ProviderHttpRequest Redirected(ProviderHttpRequest request, Uri next, HttpStatusCode status)
    {
        var becomesGet = status == HttpStatusCode.SeeOther
            ? request.Method != HttpMethod.Head
            : status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found && request.Method == HttpMethod.Post;
        return becomesGet
            ? request with { Url = next, Method = HttpMethod.Get, Body = null, ContentType = null }
            : request with { Url = next };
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
