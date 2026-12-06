namespace Reelay.Extensions.Repositories;

/// <summary>The checks every fetched index passes before Reelay uses it (docs/extensions.md, Signing).</summary>
public static class IndexVerifier
{
    /// <summary>Signed with <paramref name="publicKeyPem"/>, naming that key, readable and valid.</summary>
    /// <exception cref="ExtensionException">Any check fails.</exception>
    public static RepositoryIndex Verify(FetchedIndex fetched, string publicKeyPem)
    {
        if (!RepositoryKeys.Verify(publicKeyPem, fetched.Json, fetched.Signature))
            throw new ExtensionException("index.json is not signed with the repository's key");
        var index = Parse(fetched.Json);
        var keyId = KeyIdOf(publicKeyPem);
        if (!string.Equals(index.KeyId, keyId, StringComparison.Ordinal))
            throw new ExtensionException($"index.json names key {index.KeyId} but is signed with {keyId}");
        return index;
    }

    /// <exception cref="ExtensionException">An older index than the last one accepted (a replay).</exception>
    public static void CheckSequence(RepositoryIndex index, long lastSequence)
    {
        if (index.Sequence < lastSequence)
            throw new ExtensionException($"index.json has sequence {index.Sequence}, older than the last accepted {lastSequence}; refused as a possible replay");
    }

    /// <exception cref="ExtensionException">Not a P-256 public key.</exception>
    public static string KeyIdOf(string publicKeyPem)
    {
        try
        {
            return RepositoryKeys.KeyIdOf(publicKeyPem);
        }
        catch (InvalidDataException ex)
        {
            throw new ExtensionException(ex.Message, ex);
        }
    }

    /// <exception cref="ExtensionException">Unreadable or invalid.</exception>
    public static RepositoryIndex Parse(byte[] json)
    {
        try
        {
            return IndexJson.ParseIndex(json);
        }
        catch (InvalidDataException ex)
        {
            throw new ExtensionException(ex.Message, ex);
        }
    }
}
