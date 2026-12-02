using System.Text.RegularExpressions;

namespace Reelay.Api.Configuration;

public static partial class SecretNames
{
    public static bool LooksSecret(string propertyName) =>
        SecretWord().IsMatch(propertyName) && !PlaceSuffix().IsMatch(propertyName);

    [GeneratedRegex("api_?key|password|passwd|passphrase|secret|token|encryptionkey|privatekey|credential", RegexOptions.IgnoreCase)]
    private static partial Regex SecretWord();

    // "ApiKeyHeader", "TokenUrl", "SecretFile" name where a secret lives, not the secret itself.
    [GeneratedRegex("(header|url|uri|endpoint|path|file|name|type|lifetime|expiry|expiration|seconds|minutes|hours|enabled)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceSuffix();
}
