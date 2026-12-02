using Reelay.Api.Configuration;
using Reelay.Api.Security;

namespace Reelay.Api.Hosting;

public static class StartupLog
{
    public static void LogStartupState(this WebApplication app)
    {
        var bootstrap = app.Services.GetRequiredService<ReelayBootstrap>();
        app.Logger.LogInformation("Data directory {DataDirectory}, config file {ConfigFile} ({State})",
            bootstrap.DataDirectory, bootstrap.ConfigFile, File.Exists(bootstrap.ConfigFile) ? "found" : "not present");
        app.LogAuthState();
    }
}
