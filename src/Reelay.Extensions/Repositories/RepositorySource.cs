using System.Text.RegularExpressions;

namespace Reelay.Extensions.Repositories;

/// <summary>
/// Where a repository's files are. Accepts a GitHub repository (<c>https://github.com/owner/repo</c>, read from
/// its <c>repo</c> branch) or the https URL of an <c>index.json</c>. A private GitHub repository is read through
/// the GitHub API with an access token; the token is never sent anywhere else.
/// </summary>
public sealed partial class RepositorySource
{
    public const string IndexFile = "index.json";
    public const string PublicKeyFile = "publicKey.pem";
    public const string SignatureExtension = ".sig";
    public const string PublishedBranch = "repo";

    private readonly string? _owner;
    private readonly string? _repository;

    private RepositorySource(Uri baseUrl, string? owner, string? repository)
    {
        BaseUrl = baseUrl;
        _owner = owner;
        _repository = repository;
    }

    /// <summary>The folder index.json is in; package URLs are relative to it.</summary>
    public Uri BaseUrl { get; }

    public bool IsGitHub => _owner is not null;

    /// <exception cref="FormatException">Not a GitHub repository or an https index.json URL.</exception>
    public static RepositorySource Parse(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new FormatException("Enter an https URL: a GitHub repository or an index.json.");

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var match = GitHubPath().Match(uri.AbsolutePath);
            if (!match.Success)
                throw new FormatException("Enter a GitHub repository as https://github.com/owner/repository.");
            var (owner, repository) = (match.Groups["owner"].Value, match.Groups["repo"].Value);
            return new RepositorySource(new Uri($"https://raw.githubusercontent.com/{owner}/{repository}/{PublishedBranch}/"), owner, repository);
        }

        if (!uri.AbsolutePath.EndsWith("/" + IndexFile, StringComparison.Ordinal) || !string.IsNullOrEmpty(uri.Query))
            throw new FormatException($"Enter a GitHub repository or the URL of an {IndexFile}.");
        return new RepositorySource(new Uri(uri, "./"), null, null);
    }

    /// <summary>The URL of a file in the repository; with a token, a GitHub API URL that serves the raw file.</summary>
    public Uri FileUrl(string relativePath, bool withToken) =>
        withToken && IsGitHub
            ? new Uri($"https://api.github.com/repos/{_owner}/{_repository}/contents/{relativePath}?ref={PublishedBranch}")
            : new Uri(BaseUrl, relativePath);

    [GeneratedRegex(@"^/(?<owner>[A-Za-z0-9-]{1,39})/(?<repo>[A-Za-z0-9._-]{1,100}?)(\.git)?/?$")]
    private static partial Regex GitHubPath();
}
