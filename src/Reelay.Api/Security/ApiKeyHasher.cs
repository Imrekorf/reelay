using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Reelay.Api.Security;

public static class ApiKeyHasher
{
    public const string KeyPrefix = "rly_";
    public const int DisplayPrefixLength = 10;

    /// <summary>A new random key ("rly_" + 43 base64url characters).</summary>
    public static string Generate() =>
        KeyPrefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Lowercase hex SHA-256 of the key.</summary>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim())));

    public static string DisplayPrefix(string key) => key[..Math.Min(DisplayPrefixLength, key.Length)];
}
