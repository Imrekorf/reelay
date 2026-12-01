using System.Security.Cryptography;
using System.Text;

namespace Reelay.Core.Security;

/// <summary>Encrypts values at rest. Implementations must be deterministic in format, not in output.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    /// <summary>Values without the "enc:" prefix are returned unchanged (plain values from older versions).</summary>
    string Unprotect(string value);

    bool IsProtected(string value);
}

/// <summary>AES-256-GCM. Format: <c>enc:v1:</c> + base64(nonce[12] | ciphertext | tag[16]).</summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const string Prefix = "enc:v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key;

    public AesGcmSecretProtector(byte[] key)
    {
        if (key.Length != 32)
            throw new ArgumentException("The encryption key must be 32 bytes (256 bit).", nameof(key));
        _key = key;
    }

    public bool IsProtected(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(string plaintext)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[NonceSize + plain.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length, TagSize));
        return Prefix + Convert.ToBase64String(output);
    }

    public string Unprotect(string value)
    {
        if (!IsProtected(value))
            return value;

        var data = Convert.FromBase64String(value[Prefix.Length..]);
        if (data.Length < NonceSize + TagSize)
            throw new CryptographicException("Encrypted value is too short.");

        var cipherLength = data.Length - NonceSize - TagSize;
        var plain = new byte[cipherLength];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(
            data.AsSpan(0, NonceSize),
            data.AsSpan(NonceSize, cipherLength),
            data.AsSpan(NonceSize + cipherLength, TagSize),
            plain);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>
    /// Key from <paramref name="base64Key"/> when given; otherwise read from (or generated into)
    /// <paramref name="keyFilePath"/> with owner-only permissions.
    /// </summary>
    public static byte[] LoadOrCreateKey(string? base64Key, string keyFilePath)
    {
        if (!string.IsNullOrWhiteSpace(base64Key))
            return Convert.FromBase64String(base64Key.Trim());

        if (File.Exists(keyFilePath))
            return Convert.FromBase64String(File.ReadAllText(keyFilePath).Trim());

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFilePath))!);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(keyFilePath, Convert.ToBase64String(key));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return key;
    }
}
