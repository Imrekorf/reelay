using Reelay.Core.Engine.Scoring;
using Reelay.Core.Entities;
using Reelay.Core.Options;

namespace Reelay.Engine.Tests;

public class ScoringTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ScoringOptions Options = new();

    private static ProviderAttempt A(string key, AttemptStage stage, AttemptOutcome outcome, double daysAgo = 0, double? progress = null, long ms = 0, double? bps = null) =>
        new() { ProviderKey = key, Stage = stage, Outcome = outcome, At = Now.AddDays(-daysAgo), Progress = progress, DurationMs = ms, BytesPerSecond = bps };

    private static IReadOnlyDictionary<string, Reelay.Core.Services.ProviderScore> Compute(params ProviderAttempt[] attempts) =>
        ScoreCalculator.Compute(["a", "b"], attempts, new Dictionary<string, ProviderState>(), Options, Now);

    [Fact]
    public void New_provider_starts_neutral()
    {
        var s = Compute()["a"];
        Assert.Equal(0.5, s.Reliability, 6);
        Assert.Equal(0.5, s.Availability, 6);
        Assert.Equal(0.5, s.Speed, 6);
        Assert.Equal(0.5, s.Score, 6);
    }

    [Fact]
    public void Bayesian_prior_damps_few_observations()
    {
        // one delivery: (1+2)/(1+0+4) = 0.6; one hard failure: 2/(0+1+4) = 0.4
        Assert.Equal(0.6, Compute(A("a", AttemptStage.Validate, AttemptOutcome.Success))["a"].Reliability, 6);
        Assert.Equal(0.4, Compute(A("a", AttemptStage.Resolve, AttemptOutcome.Blocked))["a"].Reliability, 6);
    }

    [Fact]
    public void Recency_weight_halves_per_half_life()
    {
        Assert.Equal(0.5, ScoreCalculator.RecencyWeight(Now.AddDays(-7), Now, 7), 6);
        // failure 7 days old weighs 0.5 → 2 / (0.5 + 4)
        Assert.Equal(2 / 4.5, Compute(A("a", AttemptStage.Resolve, AttemptOutcome.Error, daysAgo: 7))["a"].Reliability, 6);
        // outside the window → ignored
        Assert.Equal(0.5, Compute(A("a", AttemptStage.Resolve, AttemptOutcome.Error, daysAgo: 31))["a"].Reliability, 6);
    }

    [Fact]
    public void Partial_download_failure_weighs_half_plus_half_progress()
    {
        var early = Compute(A("a", AttemptStage.Download, AttemptOutcome.PartialFailure, progress: 0))["a"].Reliability;
        var late = Compute(A("a", AttemptStage.Download, AttemptOutcome.PartialFailure, progress: 0.8))["a"].Reliability;
        Assert.Equal(2 / 4.5, early, 6);       // weight 0.5
        Assert.Equal(2 / (4 + 0.9), late, 6);  // weight 0.5 + 0.4
        Assert.True(late < early);
    }

    [Fact]
    public void Neutral_outcomes_do_not_touch_reliability_but_not_available_lowers_availability()
    {
        var s = Compute(
            A("a", AttemptStage.Resolve, AttemptOutcome.NotAvailable),
            A("a", AttemptStage.Resolve, AttemptOutcome.NotAvailable),
            A("a", AttemptStage.Download, AttemptOutcome.Expired),
            A("a", AttemptStage.Import, AttemptOutcome.ImportFailed),
            A("a", AttemptStage.Resolve, AttemptOutcome.Cancelled),
            A("a", AttemptStage.Download, AttemptOutcome.LocalError))["a"];
        Assert.Equal(0.5, s.Reliability, 6);
        Assert.Equal(1 - 3.0 / 4, s.Availability, 6); // 1 − (2+1)/(2+2)
    }

    [Fact]
    public void Speed_is_normalised_against_other_providers()
    {
        var s = Compute(
            A("a", AttemptStage.Resolve, AttemptOutcome.Success, ms: 1000),
            A("b", AttemptStage.Resolve, AttemptOutcome.Success, ms: 4000),
            A("a", AttemptStage.Download, AttemptOutcome.Success, bps: 1_000_000),
            A("b", AttemptStage.Download, AttemptOutcome.Success, bps: 4_000_000));
        Assert.Equal((1 + 0.25) / 2, s["a"].Speed, 6);
        Assert.Equal((0.25 + 1) / 2, s["b"].Speed, 6);
    }

    [Fact]
    public void Score_uses_configured_weights()
    {
        var s = Compute(A("a", AttemptStage.Validate, AttemptOutcome.Success))["a"];
        Assert.Equal(0.6 * s.Reliability + 0.2 * s.Speed + 0.2 * s.Availability, s.Score, 6);
    }

    [Fact]
    public void Cooldown_after_consecutive_failures_and_cleared_by_delivery()
    {
        var o = new ScoringOptions { CooldownFailures = 3, CooldownMinutes = 60 };
        var state = new ProviderState { Key = "a" };
        var fail = A("a", AttemptStage.Resolve, AttemptOutcome.Blocked);

        AttemptRecorder.ApplyOutcome(state, fail, o, Now);
        AttemptRecorder.ApplyOutcome(state, A("a", AttemptStage.Resolve, AttemptOutcome.NotAvailable), o, Now); // neutral: no reset
        AttemptRecorder.ApplyOutcome(state, A("a", AttemptStage.Resolve, AttemptOutcome.Success), o, Now);      // resolve success alone: no reset
        AttemptRecorder.ApplyOutcome(state, fail, o, Now);
        Assert.Null(state.CooldownUntil);
        AttemptRecorder.ApplyOutcome(state, fail, o, Now);
        Assert.Equal(Now.AddMinutes(60), state.CooldownUntil);
        Assert.Equal(0, state.ConsecutiveFailures);

        AttemptRecorder.ApplyOutcome(state, A("a", AttemptStage.Validate, AttemptOutcome.Success), o, Now);
        Assert.Null(state.CooldownUntil);
    }

    [Fact]
    public void Rank_puts_cooldown_last_and_keeps_priority_order_on_ties()
    {
        var scores = ScoreCalculator.Compute(["a", "b", "c"], [A("b", AttemptStage.Validate, AttemptOutcome.Success)],
            new Dictionary<string, ProviderState> { ["b"] = new() { Key = "b", CooldownUntil = Now.AddMinutes(5) } }, Options, Now);
        Assert.Equal(["c", "a", "b"], ProviderScorer.Rank(["c", "a", "b"], scores, Now).ToList());
    }

    [Fact]
    public async Task Recorder_persists_attempt_updates_state_and_invalidates_scores()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        var scorer = host.Get<Reelay.Core.Services.IProviderScorer>();
        Assert.Equal(0.5, (await scorer.GetScoresAsync(default))["a"].Reliability, 6);

        var recorder = host.Get<Reelay.Core.Services.IAttemptRecorder>();
        for (var i = 0; i < 3; i++)
            await recorder.RecordAsync(new ProviderAttempt { ProviderKey = "a", Stage = AttemptStage.Resolve, Outcome = AttemptOutcome.Error, Detail = new string('x', 900), At = host.Time.GetUtcNow() });

        var attempts = await host.GetAttemptsAsync();
        Assert.Equal(3, attempts.Count);
        var scores = await scorer.GetScoresAsync(default);
        Assert.Equal(2.0 / 7, scores["a"].Reliability, 6);
        Assert.True(scores["a"].InCooldown(host.Time.GetUtcNow()));
        Assert.All(attempts, a => Assert.Equal(500, a.Detail!.Length));
    }
}
