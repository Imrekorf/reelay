using Microsoft.Extensions.DependencyInjection;
using Reelay.Providers.Abstractions;
using Microsoft.EntityFrameworkCore;
using Reelay.Contracts;
using Reelay.Core.Entities;
using Reelay.Core.Requests;
using Reelay.Core.Services;

namespace Reelay.Engine.Tests;

public class RequestServiceTests
{
    private static EpisodeDto Ep(int s, int e, bool aired = true) => new(s, e, $"S{s}E{e}", null, 42, aired);

    private static readonly MediaDetailsDto Show = new(
        MediaKindDto.Tv, 100, "tt100", "Show", null, new DateOnly(2020, 1, 1), "poster", null, 45, [], null, 3, 7,
        [
            new SeasonDto(0, "Specials", 1, [Ep(0, 1)]),
            new SeasonDto(1, "S1", 3, [Ep(1, 1), Ep(1, 2), Ep(1, 3)]),
            new SeasonDto(2, "S2", 3, [Ep(2, 1), Ep(2, 2), Ep(2, 3, aired: false)]),
        ],
        [], []);

    private static string[] Expand(params SeasonSelectionDto[] selection) =>
        RequestService.ExpandEpisodes(Show, selection).Select(i => $"{i.Season}x{i.Episode}").ToArray();

    [Fact]
    public void Empty_selection_is_every_aired_episode_without_specials()
    {
        Assert.Equal(["1x1", "1x2", "1x3", "2x1", "2x2"], Expand());
    }

    [Fact]
    public void Selected_season_without_episodes_is_all_its_aired_episodes_incl_specials_when_explicit()
    {
        Assert.Equal(["0x1", "2x1", "2x2"], Expand(new SeasonSelectionDto(2), new SeasonSelectionDto(0, [])));
    }

    [Fact]
    public void Explicit_episodes_skip_unaired_dedupe_and_sort()
    {
        Assert.Equal(["1x1", "2x2"], Expand(new SeasonSelectionDto(2, [3, 2]), new SeasonSelectionDto(1, [1, 1])));
    }

    [Fact]
    public void Unknown_season_or_episode_is_a_validation_error()
    {
        Assert.Throws<RequestValidationException>(() => Expand(new SeasonSelectionDto(9)));
        Assert.Throws<RequestValidationException>(() => Expand(new SeasonSelectionDto(1, [9])));
    }

    [Fact]
    public async Task Create_validates_providers_and_extends_an_open_request_instead_of_duplicating()
    {
        await using var host = new TestHost([FakeProvider.Ok("a"), new FakeProvider("m", (_, _, _) => throw new InvalidOperationException(), tv: false)]);
        host.Metadata.Details = Show;
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IRequestService>();

        await Assert.ThrowsAsync<RequestValidationException>(() => service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, PreferredProviderKey: "nope"), RequestSource.Api, "u", default));
        await Assert.ThrowsAsync<RequestValidationException>(() => service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, PreferredProviderKey: "m"), RequestSource.Api, "u", default));

        var first = await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, [new SeasonSelectionDto(1)], "a"), RequestSource.Web, "u", default);
        Assert.Equal(3, first.Jobs.Count);
        Assert.Equal([1001, 1002, 1003], await host.WithDbAsync(db => db.Jobs.OrderBy(j => j.SortOrder).Select(j => j.SortOrder).ToListAsync()));

        var second = await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100), RequestSource.Web, "u", default);
        Assert.Equal(first.Summary.Id, second.Summary.Id);
        Assert.Equal(5, second.Jobs.Count);
        Assert.Equal(1, await host.WithDbAsync(db => db.Requests.CountAsync()));

        var again = await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, [new SeasonSelectionDto(1, [2])]), RequestSource.Web, "u", default);
        Assert.Equal(5, again.Jobs.Count);
    }

    [Fact]
    public async Task Create_stores_the_requests_minimum_quality()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        host.Metadata.Details = Show;
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IRequestService>();

        await Assert.ThrowsAsync<RequestValidationException>(() => service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, MinHeight: -1), RequestSource.Web, "u", default));

        var created = await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, MinHeight: 1080), RequestSource.Web, "u", default);
        Assert.Equal(1080, created.Summary.MinHeight);
        Assert.Equal(1080, await host.WithDbAsync(db => db.Requests.Select(r => r.MinHeight).SingleAsync()));
    }

    [Fact]
    public async Task Cancel_and_retry_update_jobs_and_request_status()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        var request = await host.AddRequestAsync(MediaKind.Tv, episodes: 2);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IRequestService>();

        Assert.True(await service.CancelAsync(request.Id, default));
        var cancelled = (await service.GetAsync(request.Id, default))!;
        Assert.Equal(RequestStatusDto.Cancelled, cancelled.Summary.Status);
        Assert.All(cancelled.Jobs, j => Assert.Equal(JobStatusDto.Cancelled, j.Status));

        Assert.True(await service.RetryAsync(request.Id, default));
        var retried = (await service.GetAsync(request.Id, default))!;
        Assert.Equal(RequestStatusDto.Pending, retried.Summary.Status);
        Assert.All(retried.Jobs, j => Assert.Equal(JobStatusDto.Pending, j.Status));

        Assert.False(await service.CancelAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task Create_skips_items_already_in_the_library_unless_replacing()
    {
        await using var host = new TestHost([FakeProvider.Ok("a")]);
        host.Metadata.Details = Show;
        host.Inventory.Existing[new LibraryItem(1, 1)] = "/lib/S01E01.mkv";
        host.Inventory.Existing[new LibraryItem(1, 2)] = "/lib/S01E02.mkv";
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IRequestService>();

        var refused = await Assert.ThrowsAsync<RequestValidationException>(() =>
            service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, [new SeasonSelectionDto(1, [1, 2])]), RequestSource.Web, "u", default));
        Assert.Contains("S01E01, S01E02", refused.Message);

        var created = await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, [new SeasonSelectionDto(1)]), RequestSource.Web, "u", default);
        Assert.Equal([3], created.Jobs.Select(j => j.Episode));

        await service.CreateAsync(new CreateRequestDto(MediaKindDto.Tv, 100, [new SeasonSelectionDto(1, [1])], ReplaceExisting: true), RequestSource.Web, "u", default);
        var jobs = await host.WithDbAsync(db => db.Jobs.OrderBy(j => j.Episode).Select(j => new { j.Episode, j.ReplaceExisting }).ToListAsync());
        Assert.Equal([(1, true), (3, false)], jobs.Select(j => (j.Episode!.Value, j.ReplaceExisting)));
    }

}
