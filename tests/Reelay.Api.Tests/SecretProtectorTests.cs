using System.Security.Cryptography;
using Reelay.Core.Security;

namespace Reelay.Api.Tests;

public sealed class SecretProtectorTests
{
    private static AesGcmSecretProtector Create() => new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Round_trip_with_random_nonce()
    {
        var protector = Create();
        var a = protector.Protect("päss wörd ✓");
        var b = protector.Protect("päss wörd ✓");

        Assert.StartsWith("enc:v1:", a);
        Assert.NotEqual(a, b);
        Assert.Equal("päss wörd ✓", protector.Unprotect(a));
        Assert.Equal("päss wörd ✓", protector.Unprotect(b));
        Assert.Equal("plain", protector.Unprotect("plain"));
    }

    [Fact]
    public void Tampered_ciphertext_is_rejected()
    {
        var protector = Create();
        var value = protector.Protect("secret");
        var bytes = Convert.FromBase64String(value["enc:v1:".Length..]);
        bytes[14] ^= 0x01;
        var tampered = "enc:v1:" + Convert.ToBase64String(bytes);

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(tampered));
    }

    [Fact]
    public void Other_key_cannot_decrypt()
    {
        var value = Create().Protect("secret");
        Assert.ThrowsAny<CryptographicException>(() => Create().Unprotect(value));
    }

    [Fact]
    public void Key_file_is_created_once_and_reused()
    {
        using var dir = new TempDirectory();
        var path = dir.File("keys/reelay.key");

        var first = AesGcmSecretProtector.LoadOrCreateKey(null, path);
        var second = AesGcmSecretProtector.LoadOrCreateKey(null, path);

        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

        var explicitKey = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(explicitKey, AesGcmSecretProtector.LoadOrCreateKey(Convert.ToBase64String(explicitKey), path));
    }
}
