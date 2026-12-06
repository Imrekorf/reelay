using System.Net.Sockets;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Reelay.Extensions.Protocol;

/// <summary>gRPC over a Unix domain socket, for both ends of the channel.</summary>
public static class UnixSocketGrpc
{
    /// <summary>Provider HTTP bodies (Http:MaxResponseBytes, 8 MiB by default) travel in one message.</summary>
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    // Both containers mount the socket folder; they may run as different users.
    private const UnixFileMode OpenToAllUsers =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    public static GrpcChannel CreateChannel(string socketPath) =>
        GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { ConnectCallback = (_, ct) => ConnectAsync(socketPath, ct) },
            MaxReceiveMessageSize = MaxMessageBytes,
            MaxSendMessageSize = MaxMessageBytes,
            ThrowOperationCanceledOnCancellation = true,
        });

    /// <summary>Serves gRPC (HTTP/2) on <paramref name="socketPath"/> only, replacing a stale socket file.</summary>
    public static WebApplicationBuilder ListenOnUnixSocket(this WebApplicationBuilder builder, string socketPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(socketPath))!);
        File.Delete(socketPath);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socketPath, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(o =>
        {
            o.MaxReceiveMessageSize = MaxMessageBytes;
            o.MaxSendMessageSize = MaxMessageBytes;
        });
        return builder;
    }

    /// <summary>Lets the other container connect once the socket exists.</summary>
    public static void OpenSocketToAllUsers(this WebApplication app, string socketPath) =>
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(socketPath, OpenToAllUsers);
        });

    private static async ValueTask<Stream> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
