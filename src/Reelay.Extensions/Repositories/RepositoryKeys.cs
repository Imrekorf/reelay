using System.Security.Cryptography;

namespace Reelay.Extensions.Repositories;

/// <summary>
/// Signature checks: ECDSA P-256 / SHA-256, signatures base64 DER (RFC 3279), as the reelay-extensions
/// publisher signs. A key id is <c>sha256:</c> + hex SHA-256 of the DER SubjectPublicKeyInfo.
/// </summary>
public static class RepositoryKeys
{
    public static bool Verify(string publicKeyPem, byte[] data, string signature)
    {
        try
        {
            using var key = Import(publicKeyPem);
            return key.VerifyData(data, Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <exception cref="InvalidDataException">Not a P-256 public key.</exception>
    public static string KeyIdOf(string publicKeyPem)
    {
        try
        {
            using var key = Import(publicKeyPem);
            return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("publicKey.pem is not an ECDSA P-256 public key", ex);
        }
    }

    private static ECDsa Import(string publicKeyPem)
    {
        var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        if (key.KeySize != 256)
        {
            key.Dispose();
            throw new CryptographicException("not a P-256 key");
        }
        return key;
    }
}
