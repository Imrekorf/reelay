using System.Text;
using Reelay.Core.Entities;
using Reelay.Core.Security;

namespace Reelay.Extensions.Repositories;

/// <summary>A stored repository's source, access token and last verified index.</summary>
public sealed class RepositoryAccess(ISecretProtector protector)
{
    public RepositorySource Source(ExtensionRepository repository) => RepositorySource.Parse(repository.SourceUrl);

    public string? Token(ExtensionRepository repository) =>
        repository.AccessToken is null ? null : protector.Unprotect(repository.AccessToken);

    public string? ProtectToken(string? token) => string.IsNullOrWhiteSpace(token) ? null : protector.Protect(token.Trim());

    public static RepositoryIndex Index(ExtensionRepository repository) =>
        IndexVerifier.Parse(Encoding.UTF8.GetBytes(repository.IndexJson));
}
