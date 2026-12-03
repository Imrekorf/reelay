using Microsoft.Extensions.Options;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

/// <summary>Streams at least <paramref name="MinHeight"/> tall are wanted; lower ones are a fallback only when <paramref name="AcceptLower"/>.</summary>
public sealed record QualityRequirement(int MinHeight, bool AcceptLower)
{
    /// <summary>A known height below the minimum that may not be used as a fallback.</summary>
    public bool Rejects(int? height) => !AcceptLower && height < MinHeight;
}

/// <summary>Orders a provider's streams by quality (Selection options) and audio language (Downloader:PreferredAudioLanguages).</summary>
public sealed class StreamChooser(IOptionsMonitor<SelectionOptions> selection, IOptionsMonitor<DownloaderOptions> downloader)
{
    /// <summary>Selection:MinHeight and Selection:AcceptLowerQuality.</summary>
    public QualityRequirement Configured =>
        new(selection.CurrentValue.MinHeight, selection.CurrentValue.AcceptLowerQuality);

    /// <summary>A request's own minimum is strict; without one the configured requirement applies.</summary>
    public QualityRequirement For(MediaRequest request) =>
        request.MinHeight is { } height ? new(height, AcceptLower: false) : Configured;

    /// <summary>
    /// Streams worth trying, best first: those at least MinHeight tall (or of unknown height), then, when lower
    /// quality is accepted, the lower ones. Each tier puts preferred audio first, then unknown, then other languages;
    /// ties keep provider order (good tier) or go tallest first (lower tier).
    /// </summary>
    public IReadOnlyList<ResolvedStream> Order(IReadOnlyList<ResolvedStream> streams, QualityRequirement? quality = null)
    {
        var q = quality ?? Configured;
        var rank = AudioRanker(downloader.CurrentValue.PreferredAudioLanguages);
        var good = streams.Where(s => s.Height is null || s.Height >= q.MinHeight).OrderBy(rank);
        var lower = q.AcceptLower
            ? streams.Where(s => s.Height < q.MinHeight).OrderBy(rank).ThenByDescending(s => s.Height)
            : Enumerable.Empty<ResolvedStream>();
        return good.Concat(lower).ToList();
    }

    public ResolvedStream? Choose(IReadOnlyList<ResolvedStream> streams, QualityRequirement? quality = null) =>
        Order(streams, quality).FirstOrDefault();

    private static Func<ResolvedStream, int> AudioRanker(IReadOnlyList<string> preferred) => stream =>
    {
        if (stream.AudioLanguage is null)
            return preferred.Count;
        var index = preferred.Select(p => p.Trim()).ToList().FindIndex(p => p.Equals(stream.AudioLanguage, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : preferred.Count + 1;
    };
}
