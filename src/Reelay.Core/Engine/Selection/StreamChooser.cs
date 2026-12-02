using Microsoft.Extensions.Options;
using Reelay.Core.Options;
using Reelay.Providers.Abstractions;

namespace Reelay.Core.Engine.Selection;

/// <summary>Orders a provider's streams by quality (Selection options) and audio language (Downloader:PreferredAudioLanguages).</summary>
public sealed class StreamChooser(IOptionsMonitor<SelectionOptions> selection, IOptionsMonitor<DownloaderOptions> downloader)
{
    /// <summary>
    /// Streams worth trying, best first: those at least MinHeight tall (or of unknown height), then, when lower
    /// quality is accepted, the lower ones. Each tier puts preferred audio first, then unknown, then other languages;
    /// ties keep provider order (good tier) or go tallest first (lower tier).
    /// </summary>
    public IReadOnlyList<ResolvedStream> Order(IReadOnlyList<ResolvedStream> streams, bool? acceptLower = null)
    {
        var o = selection.CurrentValue;
        var rank = AudioRanker(downloader.CurrentValue.PreferredAudioLanguages);
        var good = streams.Where(s => s.Height is null || s.Height >= o.MinHeight).OrderBy(rank);
        var lower = acceptLower ?? o.AcceptLowerQuality
            ? streams.Where(s => s.Height < o.MinHeight).OrderBy(rank).ThenByDescending(s => s.Height)
            : Enumerable.Empty<ResolvedStream>();
        return good.Concat(lower).ToList();
    }

    public ResolvedStream? Choose(IReadOnlyList<ResolvedStream> streams, bool? acceptLower = null) =>
        Order(streams, acceptLower).FirstOrDefault();

    private static Func<ResolvedStream, int> AudioRanker(IReadOnlyList<string> preferred) => stream =>
    {
        if (stream.AudioLanguage is null)
            return preferred.Count;
        var index = preferred.Select(p => p.Trim()).ToList().FindIndex(p => p.Equals(stream.AudioLanguage, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : preferred.Count + 1;
    };
}
