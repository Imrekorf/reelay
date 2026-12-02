using Microsoft.Data.Sqlite;
using Reelay.Core.Security;

namespace Reelay.Api.Configuration;

/// <summary>The highest configuration layer: overrides from the settings page, secrets decrypted.</summary>
public sealed class DatabaseConfigurationSource(string connectionString, ISecretProtector protector) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new DatabaseConfigurationProvider(connectionString, protector);
}

public sealed class DatabaseConfigurationProvider(string connectionString, ISecretProtector protector) : ConfigurationProvider
{
    public IReadOnlyList<string> Errors { get; private set; } = [];

    public void Reload()
    {
        Load();
        OnReload();
    }

    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        try
        {
            foreach (var (key, value) in ReadOverrides())
            {
                if (!SettingsCatalog.IsBootstrapKey(key) && TryDecrypt(key, value, errors, out var plain))
                    data[key] = plain;
            }
        }
        catch (SqliteException ex)
        {
            errors.Add(ex.Message);
        }

        Data = data;
        Errors = errors;
    }

    private List<(string Key, string? Value)> ReadOverrides()
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        if (!SettingsTableExists(connection))
            return []; // before the first migration

        using var command = connection.CreateCommand();
        command.CommandText = """SELECT "Key", "Value" FROM "Settings" """;
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string?)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return rows;
    }

    private static bool SettingsTableExists(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'Settings'";
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private bool TryDecrypt(string key, string? value, List<string> errors, out string? plain)
    {
        plain = value;
        if (value is null || !protector.IsProtected(value))
            return true;
        try
        {
            plain = protector.Unprotect(value);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            errors.Add($"{key}: cannot decrypt; was the encryption key changed?");
            return false;
        }
    }
}
