using System.ComponentModel;
using System.Diagnostics;

namespace Reelay.Core.Infrastructure;

public sealed record ProcessRunResult(int ExitCode, bool TimedOut, string? StartError);

/// <summary>
/// Runs an external tool without a shell (ArgumentList only), streams its output line by line and kills the
/// whole process tree on cancellation or timeout.
/// </summary>
public static class ProcessRunner
{
    public const string StartFailurePrefix = "Could not start";

    /// <exception cref="OperationCanceledException">When <paramref name="cancellationToken"/> is cancelled (process tree killed).</exception>
    public static async Task<ProcessRunResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        Action<string>? onStdout,
        Action<string>? onStderr,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                return new ProcessRunResult(-1, false, $"{StartFailurePrefix} '{fileName}'.");
        }
        catch (Win32Exception ex)
        {
            return new ProcessRunResult(-1, false, $"{StartFailurePrefix} '{fileName}': {ex.Message}");
        }

        var stdoutTask = PumpAsync(process.StandardOutput, onStdout);
        var stderrTask = PumpAsync(process.StandardError, onStderr);

        using var timeoutCts = timeout is { } t && t > TimeSpan.Zero ? new CancellationTokenSource(t) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            timedOut = !cancellationToken.IsCancellationRequested;
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { /* zombie; nothing more we can do */ }
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Drain remaining output (bounded: a killed process closes its pipes).
        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (TimeoutException) { }

        return new ProcessRunResult(timedOut ? -1 : process.ExitCode, timedOut, null);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string>? onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (onLine is null)
                continue;
            try { onLine(line); }
            catch { /* a faulty consumer must not stall the pipe */ }
        }
    }
}
