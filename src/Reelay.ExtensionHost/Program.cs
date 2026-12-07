namespace Reelay.ExtensionHost;

internal static class Program
{
    private static Task Main(string[] args) => ExtensionHostApp.Build(args).RunAsync();
}
