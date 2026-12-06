using Reelay.Extensions.Protocol;

namespace Reelay.ExtensionHost;

/// <summary>
/// The sandbox process: serves the <c>ExtensionHost</c> gRPC service on a Unix socket and reaches the network only
/// through the API's gateway socket. Meant to run in a container without network (docs/extensions.md).
/// </summary>
public static class ExtensionHostApp
{
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        var section = builder.Configuration.GetSection(ExtensionHostOptions.Section);
        var options = section.Get<ExtensionHostOptions>() ?? new ExtensionHostOptions();
        if (string.IsNullOrWhiteSpace(options.Socket) || string.IsNullOrWhiteSpace(options.GatewaySocket))
            throw new InvalidOperationException("ExtensionHost:Socket and ExtensionHost:GatewaySocket must be set.");

        builder.ListenOnUnixSocket(options.Socket);
        builder.Services.Configure<ExtensionHostOptions>(section);
        builder.Services.AddSingleton(new Gateway.GatewayClient(UnixSocketGrpc.CreateChannel(options.GatewaySocket)));
        builder.Services.AddSingleton<LoadedProviders>();
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapGrpcService<ExtensionHostService>();
        app.OpenSocketToAllUsers(options.Socket);
        app.Lifetime.ApplicationStarted.Register(() => _ = app.Services.GetRequiredService<LoadedProviders>().All.Count());
        return app;
    }
}
