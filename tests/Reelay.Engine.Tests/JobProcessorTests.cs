using Reelay.Core.Entities;
using Reelay.Core.Services;
using Reelay.Providers.Abstractions;

namespace Reelay.Engine.Tests;

public class JobProcessorTests
{
    private static void AssertStages(IEnumerable<ProviderAttempt> attempts, params string[] expected) =>
        Assert.Equal(expected, attempts.Select(a => $"{a.ProviderKey}:{a.Stage}:{a.Outcome}").ToArray());

    [Fact]
    public async Task Failing_preferred_provider_falls_back_to_auto_and_the_winner_becomes_sticky()
    {
        await using var host = new TestHost([FakeProvider.Failing("a"), FakeProvider.Ok("b")]);
        var request = await host.AddRequestAsync(MediaKind.Movie, preferred: "a");

        await host.ProcessAsync(request.Jobs[0].Id);

        var job = await host.GetJobAsync(request.Jobs[0].Id);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("b", job.ProviderKey);
        Assert.Equal("b", job.Request.StickyProviderKey);
        Assert.Equal(RequestStatus.Completed, job.Request.Status);
        AssertStages(await host.GetAttemptsAsync(job.Id),
            "a:Resolve:Blocked", "b:Resolve:Success", "b:Download:Success", "b:Validate:Success", "b:Import:Success");
    }

    [Fact]
    public async Task Sticky_provider_is_tried_first_for_the_next_episode()
    {
        // "a" is preferred but lacks episode 1; "b" delivers it and must then win episode 2 without asking "a".
        var a = new FakeProvider("a", (m, _, _) => Task.FromResult(m.Episode == 1 ? ResolveResult.NotFound() : ResolveResult.Found(Streams.Hls("a"))));
        var b = FakeProvider.Ok("b");
        await using var host = new TestHost([a, b]);
        var request = await host.AddRequestAsync(MediaKind.Tv, episodes: 2, preferred: "a");

        await host.ProcessAsync(request.Jobs[0].Id);
        await host.ProcessAsync(request.Jobs[1].Id);

        Assert.Equal([1], a.Calls.Select(c => c.Episode!.Value));
        Assert.Equal([1, 2], b.Calls.Select(c => c.Episode!.Value));
        Assert.Equal("b", (await host.GetJobAsync(request.Jobs[1].Id)).ProviderKey);
    }

    [Fact]
    public async Task Expired_stream_is_re_resolved_once_then_the_next_provider_is_used()
    {
        var a = FakeProvider.Ok("a");
        var b = FakeProvider.Ok("b");
        await using var host = new TestHost([a, b]);
        host.Downloader.Behaviour = (spec, n) => spec.Stream.Url.AbsolutePath.StartsWith("/a-") ? FakeDownloader.Fail(DownloadFailure.Expired, 0.3) : null;
        var request = await host.AddRequestAsync(MediaKind.Tv);

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Equal(2, a.Calls.Count);
        Assert.Equal("b", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
        AssertStages((await host.GetAttemptsAsync(request.Jobs[0].Id)).Where(x => x.Stage <= AttemptStage.Download),
            "a:Resolve:Success", "a:Download:Expired", "a:Resolve:Success", "a:Download:Expired",
            "b:Resolve:Success", "b:Download:Success");
    }

    [Fact]
    public async Task Expired_stream_that_works_after_re_resolve_stays_with_the_provider()
    {
        var a = FakeProvider.Ok("a");
        await using var host = new TestHost([a, FakeProvider.Ok("b")]);
        host.Downloader.Behaviour = (_, n) => n == 1 ? FakeDownloader.Fail(DownloadFailure.Expired, 0.5) : null;
        var request = await host.AddRequestAsync(MediaKind.Movie);

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Equal(2, a.Calls.Count);
        Assert.Equal("a", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
    }

    [Fact]
    public async Task Import_failure_keeps_the_file_and_retries_only_the_import()
    {
        var b = FakeProvider.Ok("b");
        await using var host = new TestHost([FakeProvider.Ok("a"), b]);
        host.Importer.Behaviour = (_, n) => new ImportResult(n > 1, n > 1 ? "/library/movie.mkv" : null, n > 1 ? null : "Radarr rejected");
        var request = await host.AddRequestAsync(MediaKind.Movie);
        var jobId = request.Jobs[0].Id;

        await host.ProcessAsync(jobId);

        var job = await host.GetJobAsync(jobId);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.Equal(host.Time.GetUtcNow().AddMinutes(15), job.NotBefore);
        Assert.True(File.Exists(job.OutputPath));
        Assert.Empty(b.Calls);

        host.Time.Advance(TimeSpan.FromMinutes(16));
        await host.ProcessAsync(jobId);

        job = await host.GetJobAsync(jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal("/library/movie.mkv", job.OutputPath);
        Assert.Single(host.Downloader.Calls);
        Assert.Empty(b.Calls);
        Assert.DoesNotContain(await host.GetAttemptsAsync(jobId), x => ScoreCalculatorIsBad(x));
    }

    private static bool ScoreCalculatorIsBad(ProviderAttempt a) => Reelay.Core.Engine.Scoring.ScoreCalculator.IsBad(a.Outcome);

    [Fact]
    public async Task Hedging_starts_the_next_candidate_and_prefers_the_earlier_one_when_it_answers()
    {
        var a = new FakeProvider("a", async (_, _, ct) => { await Task.Delay(400, ct); return ResolveResult.Found(Streams.Hls("a")); });
        var b = new FakeProvider("b", async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ResolveResult.NotFound(); });
        await using var host = new TestHost([a, b], new() { ["Selection:HedgeAfterSeconds"] = "0.1" });
        var request = await host.AddRequestAsync(MediaKind.Movie, preferred: "a");

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Single(b.Calls); // hedge started
        Assert.Equal("a", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
        var attempts = await host.GetAttemptsAsync(request.Jobs[0].Id);
        Assert.Contains(attempts, x => x is { ProviderKey: "b", Stage: AttemptStage.Resolve, Outcome: AttemptOutcome.Cancelled });
        Assert.Contains(attempts, x => x is { ProviderKey: "a", Stage: AttemptStage.Resolve, Outcome: AttemptOutcome.Success });
    }

    [Fact]
    public async Task Hedging_takes_the_later_candidate_when_the_first_does_not_answer()
    {
        var a = new FakeProvider("a", async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ResolveResult.NotFound(); });
        await using var host = new TestHost([a, FakeProvider.Ok("b")], new() { ["Selection:HedgeAfterSeconds"] = "0.1" });
        var request = await host.AddRequestAsync(MediaKind.Movie, preferred: "a");

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Equal("b", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
    }

    [Fact]
    public async Task Rejected_stream_tries_the_providers_next_stream_before_the_next_provider()
    {
        var a = new FakeProvider("a", (_, _, _) => Task.FromResult(ResolveResult.Found(Streams.Hls("nova"), Streams.Hls("astra"))));
        var b = FakeProvider.Ok("b");
        await using var host = new TestHost([a, b]);
        var validations = 0;
        host.Validator.Behaviour = _ => ++validations == 1 ? new ValidationResult(false, null, "no video stream") : null;
        var request = await host.AddRequestAsync(MediaKind.Movie);

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Equal(["/nova/index.m3u8", "/astra/index.m3u8"], host.Downloader.Calls.Select(c => c.Stream.Url.AbsolutePath));
        Assert.Equal("a", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
        Assert.Empty(b.Calls);
    }

    [Fact]
    public async Task Blocked_download_is_retried_with_impersonation_without_blaming_the_provider()
    {
        await using var host = new TestHost([FakeProvider.Ok("a"), FakeProvider.Ok("b")]);
        host.Downloader.Behaviour = (spec, _) => spec.Stream.Impersonate is null ? FakeDownloader.Fail(DownloadFailure.Blocked) : null;
        var request = await host.AddRequestAsync(MediaKind.Movie);

        await host.ProcessAsync(request.Jobs[0].Id);

        Assert.Equal([null, "chrome"], host.Downloader.Calls.Select(c => c.Stream.Impersonate));
        Assert.Equal("a", (await host.GetJobAsync(request.Jobs[0].Id)).ProviderKey);
        AssertStages((await host.GetAttemptsAsync(request.Jobs[0].Id)).Where(x => x.Stage == AttemptStage.Download),
            "a:Download:LocalError", "a:Download:Success");
    }

    [Fact]
    public async Task Exhausted_candidates_back_off_and_fail_after_max_attempts()
    {
        await using var host = new TestHost([FakeProvider.Failing("a"), FakeProvider.Failing("b", ResolveOutcome.NotAvailable)]);
        var request = await host.AddRequestAsync(MediaKind.Movie);
        var jobId = request.Jobs[0].Id;

        for (var round = 1; round <= 3; round++)
        {
            await host.ProcessAsync(jobId);
            var job = await host.GetJobAsync(jobId);
            Assert.Equal(round, job.Attempts);
            Assert.Equal(round < 3 ? JobStatus.Pending : JobStatus.Failed, job.Status);
            if (round < 3)
                Assert.Equal(host.Time.GetUtcNow().AddMinutes(15 * round), job.NotBefore);
            host.Time.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal(RequestStatus.Failed, (await host.GetJobAsync(jobId)).Request.Status);
    }

    [Fact]
    public async Task Look_ahead_resolves_the_next_episode_while_downloading()
    {
        var a = FakeProvider.Ok("a");
        await using var host = new TestHost([a], new() { ["Selection:LookAhead"] = "true" });
        var request = await host.AddRequestAsync(MediaKind.Tv, episodes: 2);

        await host.ProcessAsync(request.Jobs[0].Id);
        Assert.Equal([1, 2], a.Calls.Select(c => c.Episode!.Value));

        await host.ProcessAsync(request.Jobs[1].Id);
        Assert.Equal(2, a.Calls.Count); // episode 2 used the prepared resolve
        Assert.Equal(JobStatus.Completed, (await host.GetJobAsync(request.Jobs[1].Id)).Status);
    }

    [Fact]
    public async Task Cancelling_the_job_marks_it_cancelled()
    {
        var a = new FakeProvider("a", async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return ResolveResult.NotFound(); });
        await using var host = new TestHost([a]);
        var request = await host.AddRequestAsync(MediaKind.Movie);
        using var cts = new CancellationTokenSource(200);

        await host.ProcessAsync(request.Jobs[0].Id, cts.Token);

        Assert.Equal(JobStatus.Cancelled, (await host.GetJobAsync(request.Jobs[0].Id)).Status);
    }

    [Fact]
    public async Task Existing_library_file_pauses_the_job_and_replace_imports_the_staged_file()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        host.Importer.Behaviour = (item, _) => item.Job.ReplaceExisting
            ? new ImportResult(true, "/library/movie.mkv", null)
            : new ImportResult(false, null, "exists", "/library/movie.mkv");
        var request = await host.AddRequestAsync(MediaKind.Movie);
        var jobId = request.Jobs[0].Id;

        await host.ProcessAsync(jobId);

        var job = await host.GetJobAsync(jobId);
        Assert.Equal(JobStatus.NeedsConfirmation, job.Status);
        Assert.Equal(RequestStatus.Active, job.Request.Status);
        Assert.Equal(0, job.Attempts);
        Assert.Contains("/library/movie.mkv", job.LastError);
        Assert.True(File.Exists(job.OutputPath));

        await host.ResolveExistingAsync(request.Id, replace: true);
        await host.ProcessAsync(jobId);

        job = await host.GetJobAsync(jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Single(host.Downloader.Calls);
    }

    [Fact]
    public async Task Keeping_the_existing_file_cancels_the_job_and_drops_the_staged_file()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        host.Importer.Behaviour = (_, _) => new ImportResult(false, null, "exists", "/library/movie.mkv");
        var request = await host.AddRequestAsync(MediaKind.Movie);
        var jobId = request.Jobs[0].Id;
        await host.ProcessAsync(jobId);
        var staged = (await host.GetJobAsync(jobId)).OutputPath!;

        await host.ResolveExistingAsync(request.Id, replace: false);

        var job = await host.GetJobAsync(jobId);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(RequestStatus.Cancelled, job.Request.Status);
        Assert.False(File.Exists(staged));
    }

}
