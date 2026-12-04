using Reelay.Client;
using Reelay.Contracts;

namespace Reelay.Web.Services;

/// <summary>
/// Per-circuit "is it in Jellyfin" lookup for the poster cards. Cards ask one title at a time; asks made within a
/// moment of each other (a whole grid rendering) go out as one bulk call per kind. Never throws: when Jellyfin
/// or the API can't answer, the card simply shows no badge.
/// </summary>
public sealed class LibraryBadgeService(ReelayApiClient api, ILogger<LibraryBadgeService> logger)
{
    private const int BatchSize = 100;
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(40);

    private readonly object gate = new();
    private readonly Dictionary<(MediaKindDto, int), TaskCompletionSource<LibraryStateDto?>> known = [];
    private readonly Dictionary<MediaKindDto, List<int>> queued = [];
    private bool flushScheduled;
    private DateTime unavailableUntil; // Jellyfin/the API failing: don't hammer it for a little while

    // An answer is reused for a short while only: episodes keep arriving, so "Partial" must show up soon after
    // the first one is downloaded, not only after the circuit (browser tab) is closed.
    private static readonly TimeSpan AnswerLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BackOff = TimeSpan.FromSeconds(30);
    private readonly Dictionary<(MediaKindDto, int), DateTime> asked = [];

    public Task<LibraryStateDto?> GetAsync(MediaKindDto kind, int tmdbId)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (now < unavailableUntil)
                return Task.FromResult<LibraryStateDto?>(null);
            if (known.TryGetValue((kind, tmdbId), out var existing)
                && (!existing.Task.IsCompleted || now - asked[(kind, tmdbId)] < AnswerLifetime))
                return existing.Task;

            var source = new TaskCompletionSource<LibraryStateDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
            known[(kind, tmdbId)] = source;
            asked[(kind, tmdbId)] = now;
            if (!queued.TryGetValue(kind, out var ids))
                queued[kind] = ids = [];
            ids.Add(tmdbId);

            if (!flushScheduled)
            {
                flushScheduled = true;
                _ = FlushLaterAsync();
            }
            return source.Task;
        }
    }

    private async Task FlushLaterAsync()
    {
        await Task.Delay(Window);

        Dictionary<MediaKindDto, List<int>> batch;
        lock (gate)
        {
            batch = new Dictionary<MediaKindDto, List<int>>(queued);
            queued.Clear();
            flushScheduled = false;
        }

        await Task.WhenAll(batch.SelectMany(kv => kv.Value.Chunk(BatchSize).Select(chunk => LoadAsync(kv.Key, chunk))));
    }

    private async Task LoadAsync(MediaKindDto kind, int[] ids)
    {
        IReadOnlyDictionary<int, LibraryStateDto>? states = null;
        try
        {
            states = await api.GetLibraryStatesAsync(kind, ids);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Library badges unavailable: {Reason}", ex.Message);
            // Not worth retrying for every grid; a 502/503 means Jellyfin or the API is down right now.
            if (ex is ReelayApiException { Status: 502 or 503 or 504 })
                lock (gate) unavailableUntil = DateTime.UtcNow + BackOff;
        }

        lock (gate)
        {
            foreach (var id in ids)
            {
                var state = states is not null && states.TryGetValue(id, out var s) ? s : (LibraryStateDto?)null;
                known[(kind, id)].TrySetResult(state);
                // A failed answer is forgotten so a later visit can try again.
                if (state is null)
                {
                    known.Remove((kind, id));
                    asked.Remove((kind, id));
                }
            }
        }
    }
}
