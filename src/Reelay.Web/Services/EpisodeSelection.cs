using Reelay.Contracts;

namespace Reelay.Web.Services;

public enum SelectionState { None, Partial, All }

/// <summary>
/// Season/episode selection on the media page. Unaired episodes can't be selected. Seasons without an episode
/// list (only a count) can be selected as a whole and are sent as "whole season".
/// </summary>
public sealed class EpisodeSelection
{
    private readonly Dictionary<int, SeasonDto> seasons;
    private readonly Dictionary<int, SortedSet<int>> selected = [];
    private readonly HashSet<int> wholeSeasons = [];
    // Episodes that can't be requested: already in the library, or part of a running request (owned = both).
    private readonly HashSet<(int Season, int Episode)> inLibrary = [];
    private readonly HashSet<(int Season, int Episode)> downloading = [];
    private readonly HashSet<(int Season, int Episode)> owned = [];
    private bool replaceExisting;

    public EpisodeSelection(IEnumerable<SeasonDto> seasons) =>
        this.seasons = seasons.GroupBy(s => s.Season).ToDictionary(g => g.Key, g => g.First());

    public event Action? Changed;

    public int Count => selected.Values.Sum(s => s.Count) + wholeSeasons.Sum(s => seasons[s].EpisodeCount);

    public bool IsEmpty => Count == 0 && wholeSeasons.Count == 0;

    public bool IsSelected(int season, int episode) =>
        selected.TryGetValue(season, out var eps) && eps.Contains(episode);

    public bool CanSelect(int season, int episode) =>
        !owned.Contains((season, episode)) &&
        seasons.TryGetValue(season, out var s) && s.Episodes.Any(e => e.Episode == episode && e.Aired);

    /// <summary>Episodes the library already has: they are deselected and can't be selected any more.</summary>
    public void SetOwned(IEnumerable<(int Season, int Episode)> episodes)
    {
        inLibrary.Clear();
        inLibrary.UnionWith(episodes);
        Block();
    }

    /// <summary>Episodes of a running request: they are deselected and can't be selected until it is done.</summary>
    public void SetDownloading(IEnumerable<(int Season, int Episode)> episodes)
    {
        downloading.Clear();
        downloading.UnionWith(episodes);
        Block();
    }

    public bool IsDownloading(int season, int episode) => downloading.Contains((season, episode));

    /// <summary>Episodes in the library may be selected again: their files get replaced.</summary>
    public bool ReplaceExisting
    {
        get => replaceExisting;
        set
        {
            replaceExisting = value;
            Block();
        }
    }

    // Everything that may not be requested (in the library or downloading), and the selection cleaned of it.
    private void Block()
    {
        owned.Clear();
        if (!replaceExisting) owned.UnionWith(inLibrary);
        owned.UnionWith(downloading);
        foreach (var (season, eps) in selected.ToList())
        {
            eps.RemoveWhere(e => owned.Contains((season, e)));
            if (eps.Count == 0) selected.Remove(season);
        }

        Changed?.Invoke();
    }

    public bool IsOwned(int season, int episode) => inLibrary.Contains((season, episode));

    /// <summary>Aired episodes still open for a request (all seasons, specials included).</summary>
    public int SelectableCount => seasons.Values.Sum(s =>
        s.Episodes.Count == 0 ? s.EpisodeCount : s.Episodes.Count(e => e.Aired && !owned.Contains((s.Season, e.Episode))));

    public bool HasEpisodeList(int season) => seasons.TryGetValue(season, out var s) && s.Episodes.Count > 0;

    public bool IsSelectable(int season) =>
        seasons.TryGetValue(season, out var s) && (s.Episodes.Count == 0 ? s.EpisodeCount > 0 : s.Episodes.Any(e => e.Aired && !owned.Contains((season, e.Episode))));

    public void SetEpisode(int season, int episode, bool on)
    {
        if (!CanSelect(season, episode)) return;
        if (on)
        {
            if (!selected.TryGetValue(season, out var eps)) selected[season] = eps = [];
            eps.Add(episode);
        }
        else if (selected.TryGetValue(season, out var eps))
        {
            eps.Remove(episode);
            if (eps.Count == 0) selected.Remove(season);
        }
        Changed?.Invoke();
    }

    public void Toggle(int season, int episode) => SetEpisode(season, episode, !IsSelected(season, episode));

    public SelectionState GetSeasonState(int season)
    {
        if (!seasons.TryGetValue(season, out var s)) return SelectionState.None;
        if (s.Episodes.Count == 0) return wholeSeasons.Contains(season) ? SelectionState.All : SelectionState.None;

        var aired = s.Episodes.Count(e => e.Aired && !owned.Contains((season, e.Episode)));
        var count = selected.TryGetValue(season, out var eps) ? eps.Count : 0;
        return count == 0 ? SelectionState.None : count >= aired ? SelectionState.All : SelectionState.Partial;
    }

    public void SetSeason(int season, bool on)
    {
        if (!seasons.TryGetValue(season, out var s)) return;
        if (s.Episodes.Count == 0)
        {
            if (on && s.EpisodeCount > 0) wholeSeasons.Add(season); else wholeSeasons.Remove(season);
        }
        else if (on)
        {
            var aired = s.Episodes.Where(e => e.Aired && !owned.Contains((season, e.Episode))).Select(e => e.Episode).ToList();
            if (aired.Count > 0) selected[season] = new SortedSet<int>(aired);
        }
        else
        {
            selected.Remove(season);
        }
        Changed?.Invoke();
    }

    /// <summary>Select every aired episode. Specials (season 0) only when asked.</summary>
    public void SelectAllAired(bool includeSpecials = false)
    {
        foreach (var season in seasons.Keys.Where(s => includeSpecials || s != 0))
            SetSeason(season, true);
    }

    public void Clear()
    {
        selected.Clear();
        wholeSeasons.Clear();
        Changed?.Invoke();
    }

    /// <summary>First selected (season, episode), used for "Check sources" on TV.</summary>
    public (int Season, int Episode)? First()
    {
        var first = selected.OrderBy(kv => kv.Key).FirstOrDefault();
        return first.Value is { Count: > 0 } ? (first.Key, first.Value.Min) : null;
    }

    /// <summary>The request payload: explicit episode lists; seasons without an episode list as whole seasons.</summary>
    public IReadOnlyList<SeasonSelectionDto> ToRequest() =>
        selected.Select(kv => new SeasonSelectionDto(kv.Key, kv.Value.ToList()))
            .Concat(wholeSeasons.Select(s => new SeasonSelectionDto(s)))
            .OrderBy(s => s.Season)
            .ToList();
}
