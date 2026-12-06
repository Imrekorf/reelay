using System.Net;
using System.Net.Http.Headers;

namespace Reelay.Extensions.Repositories;

/// <summary>Downloads repository files with size limits. Its HttpClient refuses the local network.</summary>
public sealed class RepositoryClient(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "Reelay.ExtensionRepositories";

    private const long MaxIndexBytes = 2 * 1024 * 1024;
    private const long MaxSmallFileBytes = 16 * 1024;
    private const long MaxPackageBytes = 64 * 1024 * 1024;

    public async Task<FetchedIndex> FetchIndexAsync(RepositorySource source, string? token, CancellationToken cancellationToken)
    {
        var json = await GetAsync(source, token, RepositorySource.IndexFile, MaxIndexBytes, cancellationToken).ConfigureAwait(false);
        var signature = await GetTextAsync(source, token, RepositorySource.IndexFile + RepositorySource.SignatureExtension, cancellationToken).ConfigureAwait(false);
        return new FetchedIndex(json, signature);
    }

    public Task<string> FetchPublicKeyAsync(RepositorySource source, string? token, CancellationToken cancellationToken) =>
        GetTextAsync(source, token, RepositorySource.PublicKeyFile, cancellationToken);

    public async Task<(byte[] Package, string Signature)> FetchPackageAsync(RepositorySource source, string? token, string path, CancellationToken cancellationToken)
    {
        var package = await GetAsync(source, token, path, MaxPackageBytes, cancellationToken).ConfigureAwait(false);
        var signature = await GetTextAsync(source, token, path + RepositorySource.SignatureExtension, cancellationToken).ConfigureAwait(false);
        return (package, signature);
    }

    private async Task<string> GetTextAsync(RepositorySource source, string? token, string path, CancellationToken cancellationToken) =>
        System.Text.Encoding.UTF8.GetString(await GetAsync(source, token, path, MaxSmallFileBytes, cancellationToken).ConfigureAwait(false));

    /// <exception cref="ExtensionException">Not found, refused, too large or unreachable.</exception>
    private async Task<byte[]> GetAsync(RepositorySource source, string? token, string path, long maxBytes, CancellationToken cancellationToken)
    {
        var withToken = !string.IsNullOrEmpty(token) && source.IsGitHub;
        using var request = new HttpRequestMessage(HttpMethod.Get, source.FileUrl(path, withToken));
        if (withToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new ExtensionException(StatusMessage(path, response.StatusCode, withToken));
            if (response.Content.Headers.ContentLength > maxBytes)
                throw new ExtensionException($"{path} is larger than {maxBytes} bytes");
            return await ReadLimitedAsync(response.Content, path, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ExtensionException($"{path}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ExtensionException($"{path}: timed out", ex);
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, string path, long maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new ExtensionException($"{path} is larger than {maxBytes} bytes");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string StatusMessage(string path, HttpStatusCode status, bool withToken) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when withToken => $"{path}: the access token was refused ({(int)status}); it may have expired",
        HttpStatusCode.NotFound when !withToken => $"{path} not found (a private repository needs an access token)",
        _ => $"{path}: HTTP {(int)status}",
    };
}

public sealed record FetchedIndex(byte[] Json, string Signature);
