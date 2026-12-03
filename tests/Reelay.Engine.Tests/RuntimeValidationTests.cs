using Reelay.Core.Engine.Validation;
using Reelay.Core.Options;
using Reelay.Core.Services;

namespace Reelay.Engine.Tests;

public class RuntimeValidationTests
{
    private static readonly ValidationOptions Defaults = new();

    private static ValidationResult Check(double actualMinutes, int expectedMinutes, bool exact = true) =>
        FfprobeValidator.Evaluate(
            new MediaFileInfo(TimeSpan.FromMinutes(actualMinutes), 1920, 1080, "h264", "aac", ["en"], 1),
            new ExpectedRuntime(expectedMinutes, exact),
            Defaults);

    [Theory]
    [InlineData(44.2, 44)] // real downloads: within 1% of the episode's TMDB runtime
    [InlineData(51.4, 51)]
    [InlineData(38, 44)]   // ±15%
    [InlineData(50, 44)]
    [InlineData(19, 22)]   // short episodes: at least ±3 min
    [InlineData(25, 22)]
    public void Close_to_the_titles_own_runtime_is_accepted(double actual, int expected) =>
        Assert.True(Check(actual, expected).IsValid);

    [Theory]
    [InlineData(2, 44, "too short")]     // trailer
    [InlineData(30, 44, "too short")]    // a different, shorter title
    [InlineData(88, 44, "too long")]     // double episode or a movie
    [InlineData(165, 139, "too long")]   // a longer cut than requested
    public void Far_from_the_titles_own_runtime_is_rejected(double actual, int expected, string reason) =>
        Assert.StartsWith(reason, Check(actual, expected).Reason);

    [Fact]
    public void Only_the_shows_typical_runtime_gets_a_wider_band()
    {
        Assert.True(Check(70, 56, exact: false).IsValid);
        Assert.False(Check(70, 56, exact: true).IsValid);
        Assert.Contains("show's typical runtime", Check(20, 56, exact: false).Reason);
    }

    [Fact]
    public void Zero_tolerance_turns_the_check_off()
    {
        var info = new MediaFileInfo(TimeSpan.FromMinutes(5), 1920, 1080, "h264", "aac", ["en"], 1);
        Assert.True(FfprobeValidator.Evaluate(info, new ExpectedRuntime(44, true), new ValidationOptions { RuntimeTolerance = 0 }).IsValid);
    }
}
