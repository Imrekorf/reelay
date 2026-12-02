namespace Reelay.Web;

internal static class ConfigurationExtensions
{
    /// <summary>
    /// Same convention as the API: defaults → config.ini (REELAY_CONFIG, default &lt;App:DataDirectory&gt;/config.ini,
    /// optional) → environment (Section__Key) → environment with REELAY_ prefix.
    /// </summary>
    public static void AddReelayConfiguration(this ConfigurationManager configuration)
    {
        var path = Environment.GetEnvironmentVariable("REELAY_CONFIG");
        if (string.IsNullOrWhiteSpace(path))
        {
            var dataDir = configuration["App:DataDirectory"] ?? configuration["REELAY_App:DataDirectory"] ?? "data";
            path = Path.Combine(dataDir, "config.ini");
        }

        configuration.AddIniFile(Path.GetFullPath(path), optional: true, reloadOnChange: false);
        configuration.AddEnvironmentVariables();
        configuration.AddEnvironmentVariables("REELAY_");
    }
}
