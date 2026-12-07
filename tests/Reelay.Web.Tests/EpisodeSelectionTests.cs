using Reelay.Contracts;
using Reelay.Web.Services;

namespace Reelay.Web.Tests;

public class EpisodeSelectionTests
{
    private static EpisodeDto Ep(int s, int e, bool aired = true) => new(s, e, $"E{e}", null, 45, aired);

    private static EpisodeSelection Create() => new(
    [
        new SeasonDto(0, "Specials", 1, [Ep(0, 1)]),
        new SeasonDto(1, null, 3, [Ep(1, 1), Ep(1, 2), Ep(1, 3)]),
        new SeasonDto(2, null, 3, [Ep(2, 1), Ep(2, 2), Ep(2, 3, aired: false)]),
        new SeasonDto(3, null, 8, []), // only a count known
    ]);

    [Fact]
    public void Unaired_episodes_cannot_be_selected()
    {
        var sel = Create();
        sel.SetEpisode(2, 3, true);
        Assert.False(sel.IsSelected(2, 3));
        Assert.True(sel.IsEmpty);
    }

    [Fact]
    public void Whole_season_selects_only_aired_episodes_and_counts_as_all()
    {
        var sel = Create();
        sel.SetSeason(2, true);

        Assert.Equal(SelectionState.All, sel.GetSeasonState(2));
        Assert.Equal(2, sel.Count);
        Assert.Equal([new SeasonSelectionDto(2, [1, 2])], sel.ToRequest(), new SelectionComparer());
    }

    [Fact]
    public void Library_episodes_are_selectable_only_when_replacing()
    {
        var sel = Create();
        sel.SetOwned([(1, 1)]);
        sel.SetDownloading([(1, 2)]);
        Assert.False(sel.CanSelect(1, 1));

        sel.ReplaceExisting = true;

        Assert.True(sel.CanSelect(1, 1));
        Assert.True(sel.IsOwned(1, 1));
        Assert.False(sel.CanSelect(1, 2));
    }

    [Fact]
    public void Partial_state_and_deselect()
    {
        var sel = Create();
        sel.SetEpisode(1, 2, true);
        Assert.Equal(SelectionState.Partial, sel.GetSeasonState(1));

        sel.SetEpisode(1, 2, false);
        Assert.Equal(SelectionState.None, sel.GetSeasonState(1));
        Assert.Empty(sel.ToRequest());
    }

    [Fact]
    public void Select_all_aired_skips_specials_and_sends_count_only_seasons_whole()
    {
        var sel = Create();
        sel.SelectAllAired();

        Assert.Equal(SelectionState.None, sel.GetSeasonState(0));
        Assert.Equal(3 + 2 + 8, sel.Count);
        Assert.Equal(
            [new SeasonSelectionDto(1, [1, 2, 3]), new SeasonSelectionDto(2, [1, 2]), new SeasonSelectionDto(3)],
            sel.ToRequest(), new SelectionComparer());
        Assert.Equal((1, 1), sel.First());
    }

    [Fact]
    public void Clear_empties_everything()
    {
        var sel = Create();
        sel.SelectAllAired(includeSpecials: true);
        sel.Clear();
        Assert.True(sel.IsEmpty);
        Assert.Null(sel.First());
    }

    private sealed class SelectionComparer : IEqualityComparer<SeasonSelectionDto>
    {
        public bool Equals(SeasonSelectionDto? x, SeasonSelectionDto? y) =>
            x?.Season == y?.Season && (x?.Episodes ?? []).SequenceEqual(y?.Episodes ?? []) && (x?.Episodes is null) == (y?.Episodes is null);

        public int GetHashCode(SeasonSelectionDto obj) => obj.Season;
    }
}
