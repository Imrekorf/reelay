using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Bazarr;
using Reelay.Integrations.Http;
using Reelay.Integrations.Jellyfin;
using Reelay.Integrations.Options;
using Reelay.Integrations.Tmdb;

namespace Reelay.Integrations.Health;

/// <summary>Configured/reachable per integration plus the external tools, for the settings page. Checks run in parallel.</summary>
public sealed class IntegrationHealth(
    ITmdbClient tmdb,
    IRadarrClient radarr,
    ISonarrClient sonarr,
    IJellyfinClient jellyfin,
    IBazarrClient bazarr,
    IHttpClientFactory httpFactory,
    IOptionsMonitor<OmdbOptions> omdbOptions,
    IOptionsMonitor<DownloaderOptions> downloaderOptions) : IIntegrationHealth
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<IntegrationStatus>> CheckAsync(CancellationToken cancellationToken)
    {
        var d = downloaderOptions.CurrentValue;
        var checks = new[]
        {
            Check("TMDB", tmdb.IsConfigured, async ct =>
            {
                await tmdb.GetConfigurationAsync(ct);
                return "OK";
            }, cancellationToken),
            Check("OMDb", omdbOptions.CurrentValue.IsConfigured, CheckOmdbAsync, cancellationToken),
            Check("Radarr", radarr.IsConfigured, async ct => Version(await radarr.GetVersionAsync(ct)), cancellationToken),
            Check("Sonarr", sonarr.IsConfigured, async ct => Version(await sonarr.GetVersionAsync(ct)), cancellationToken),
            Check("Jellyfin", jellyfin.IsConfigured, async ct =>
            {
                var (version, keyAccepted) = await jellyfin.GetStatusAsync(ct);
                if (!keyAccepted)
                    throw new IntegrationException($"{Version(version)}, but the API key was rejected");
                return Version(version);
            }, cancellationToken),
            Check("Bazarr", bazarr.IsConfigured, async ct => Version(await bazarr.GetVersionAsync(ct)), cancellationToken),
            Tool("yt-dlp", d.YtDlpPath, "--version", cancellationToken),
            Tool("ffmpeg", d.FfmpegPath, "-version", cancellationToken),
            Tool("ffprobe", d.FfprobePath, "-version", cancellationToken),
        };

        return await Task.WhenAll(checks);
    }

    private async Task<string> CheckOmdbAsync(CancellationToken ct)
    {
        var o = omdbOptions.CurrentValue;
        // A tiny, always-present title; a wrong key answers {"Response":"False","Error":"Invalid API key!"}.
        var uri = IntegrationHttp.Combine(o.BaseUrl, IntegrationHttp.BuildQuery(("i", "tt0000001"), ("apikey", o.ApiKey)));
        using var response = await httpFactory.CreateClient(IntegrationClients.Omdb).GetAsync(uri, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new IntegrationException("API key rejected");
        await IntegrationHttp.EnsureSuccessAsync(response, "OMDb", ct);
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        if (json?["Response"]?.GetValue<string>() != "True")
            throw new IntegrationException(json?["Error"]?.GetValue<string>() ?? "unexpected answer");
        return "OK";
    }

    private static string Version(string? version) => string.IsNullOrWhiteSpace(version) ? "OK" : $"v{version.TrimStart('v')}";

    private static async Task<IntegrationStatus> Check(string name, bool configured, Func<CancellationToken, Task<string>> probe,
        CancellationToken ct)
    {
        if (!configured)
            return new IntegrationStatus(name, false, false, "Not configured");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            return new IntegrationStatus(name, true, true, await probe(timeout.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IntegrationStatus(name, true, false, $"No answer within {CheckTimeout.TotalSeconds:0}s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IntegrationStatus(name, true, false, IntegrationHttp.Describe(ex));
        }
    }

    /// <summary>Runs "&lt;tool&gt; --version"; the first output line is the detail.</summary>
    internal static async Task<IntegrationStatus> Tool(string name, string? path, string versionArgument, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new IntegrationStatus(name, false, false, "No path configured");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);
        Process? process = null;
        try
        {
            process = Process.Start(new ProcessStartInfo(path, versionArgument)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
                return new IntegrationStatus(name, true, false, $"Could not start {path}");

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = (await stdout).Trim();
            if (output.Length == 0)
                output = (await stderr).Trim();

            var firstLine = output.Split('\n', 2)[0].Trim();
            return process.ExitCode == 0
                ? new IntegrationStatus(name, true, true, firstLine.Length == 0 ? "OK" : IntegrationHttp.Truncate(firstLine, 120))
                : new IntegrationStatus(name, true, false, $"Exit code {process.ExitCode}: {IntegrationHttp.Truncate(firstLine, 120)}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IntegrationStatus(name, true, false, $"{path} did not answer within {CheckTimeout.TotalSeconds:0}s");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new IntegrationStatus(name, true, false, $"{path} not found or not executable: {ex.Message}");
        }
        finally
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            process?.Dispose();
        }
    }
}
