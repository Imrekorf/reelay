using Reelay.Api.Options;
using Reelay.Core.Security;
using Reelay.Core.Services;

namespace Reelay.Api.Configuration;

public static class SettingsSetup
{
    /// <summary>Bootstrap values, encryption, the settings store and binding of the host's own options.</summary>
    public static IServiceCollection AddReelaySettings(this IServiceCollection services, ReelayBootstrap bootstrap)
    {
        services.AddSingleton(bootstrap);
        services.AddSingleton(bootstrap.Catalog);
        services.AddSingleton<ISecretProtector>(bootstrap.Protector);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SettingsStore>());
        services.AddListOptionsSupport(bootstrap.Catalog);

        services.AddOptions<DatabaseOptions>().BindConfiguration(DatabaseOptions.Section);
        services.AddOptions<SecurityOptions>().BindConfiguration(SecurityOptions.Section);
        services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.Section);
        services.AddOptions<ApiOptions>().BindConfiguration(ApiOptions.Section);
        return services;
    }
}
