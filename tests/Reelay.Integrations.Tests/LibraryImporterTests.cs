using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reelay.Core.Entities;
using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Arr;
using Reelay.Integrations.Bazarr;
using Reelay.Integrations.Jellyfin;
using Reelay.Integrations.Library;
using Reelay.Integrations.Tmdb;
using Reelay.Providers.Abstractions;

namespace Reelay.Integrations.Tests;

public class LibraryImporterTests : IDisposable
{
    private readonly TempFolder _root = new();
    private readonly IRadarrClient _radarr = Substitute.For<IRadarrClient>();
    private readonly ISonarrClient _sonarr = Substitute.For<ISonarrClient>();
    private readonly IJellyfinClient _jellyfin = Substitute.For<IJellyfinClient>();
    private readonly IBazarrClient _bazarr = Substitute.For<IBazarrClient>();
    private readonly ITmdbClient _tmdb = Substitute.For<ITmdbClient>();
    private readonly ImportOptions _import = new() { Mode = ImportMode.Direct };

    private static readonly MediaFileInfo Info = new(TimeSpan.FromMinutes(155), 1920, 1080, "h264", "aac", ["en"], 3);

    public LibraryImporterTests()
    {
        _radarr.Name.Returns("Radarr");
        _sonarr.Name.Returns("Sonarr");
    }

    public void Dispose() => _root.Dispose();

    private LibraryImporter Create() => new(
        _radarr, _sonarr, _jellyfin, _bazarr, _tmdb,
        new LibraryInventory(_radarr, _sonarr, TestOptions.Of(new LibraryOptions { RootPath = _root.Path }), TestOptions.Of(_import),
            NullLogger<LibraryInventory>.Instance),
        TestOptions.Of(new LibraryOptions { RootPath = _root.Path }),
        TestOptions.Of(_import),
        TestOptions.Of(new AppOptions { Name = "Reelay" }),
        NullLogger<LibraryImporter>.Instance)
    {
        PollInterval = TimeSpan.FromMilliseconds(1),
    };

    private ImportItem Movie(string title = "Dune: Part Two", params SubtitleFile[] subs)
    {
        var request = new MediaRequest { Kind = MediaKind.Movie, TmdbId = 693134, Title = title, Year = 2024 };
        var job = new DownloadJob { Request = request };
        var video = _root.WriteFile(".reelay-staging/job/video.mkv", "video");
        return new ImportItem(request, job, video, subs, Info, "test");
    }

    private ImportItem Episode(int season, int episode)
    {
        var request = new MediaRequest { Kind = MediaKind.Tv, TmdbId = 125988, Title = "Silo", Year = 2023 };
        var job = new DownloadJob { Request = request, Season = season, Episode = episode };
        var video = _root.WriteFile($".reelay-staging/{season}x{episode}/video.mkv", "video");
        var sub = _root.WriteFile($".reelay-staging/{season}x{episode}/video.eng.srt", "1");
        return new ImportItem(request, job, video, [new SubtitleFile(sub, "eng")], Info, "test");
    }

    [Fact]
    public async Task Direct_Movie_FileAndSidecarsGoIntoJellyfinLayout_NameSanitised()
    {
        var en = _root.WriteFile(".reelay-staging/job/a.srt", "en");
        var en2 = _root.WriteFile(".reelay-staging/job/b.srt", "en2");
        var nl = _root.WriteFile(".reelay-staging/job/c.srt", "nl");
        var item = Movie("Dune: Part Two", new SubtitleFile(en, "en"), new SubtitleFile(en2, "English"), new SubtitleFile(nl, "dut"));

        var result = await Create().ImportAsync(item, default);

        var folder = _root.Combine("movies", "Dune - Part Two (2024) [tmdbid-693134]");
        var video = Path.Combine(folder, "Dune - Part Two (2024).mkv");
        Assert.True(result.Success, result.Detail);
        Assert.Equal(video, result.FinalPath);
        Assert.Equal("video", File.ReadAllText(video));
        Assert.Equal("en", File.ReadAllText(Path.Combine(folder, "Dune - Part Two (2024).en.srt")));
        Assert.Equal("en2", File.ReadAllText(Path.Combine(folder, "Dune - Part Two (2024).en.2.srt")));
        Assert.Equal("nl", File.ReadAllText(Path.Combine(folder, "Dune - Part Two (2024).nl.srt")));
        Assert.False(File.Exists(item.VideoPath));
        await _radarr.DidNotReceive().ImportFolderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Direct_Episode_GoesIntoSeasonFolder_AndJellyfinIsNotified()
    {
        _jellyfin.IsConfigured.Returns(true);

        var result = await Create().ImportAsync(Episode(1, 2), default);

        var expected = _root.Combine("shows", "Silo (2023) [tmdbid-125988]", "Season 01", "Silo S01E02.mkv");
        Assert.True(result.Success, result.Detail);
        Assert.Equal(expected, result.FinalPath);
        Assert.True(File.Exists(Path.ChangeExtension(expected, ".en.srt")));
        await _jellyfin.Received(1).NotifyChangedAsync(
            Arg.Is<IReadOnlyList<string>>(p => p.Contains(expected)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Direct_ReusesTheRadarrFolder_WhenRadarrHasTheTitle()
    {
        _radarr.IsConfigured.Returns(true);
        _radarr.GetMovieAsync(693134, Arg.Any<CancellationToken>())
            .Returns(new ArrTitle(7, 693134, "/data/movies/Dune Part Two (2024)"));
        _import.ArrRootPath = "/data";
        _radarr.RescanAsync(7, Arg.Any<CancellationToken>()).Returns(new ArrCommand(1, "completed", null));

        var result = await Create().ImportAsync(Movie(), default);

        Assert.Equal(_root.Combine("movies", "Dune Part Two (2024)", "Dune - Part Two (2024).mkv"), result.FinalPath);
        await _radarr.Received(1).RescanAsync(7, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Arr_RejectedImport_FallsBackToDirect_AndCleansTheImportFolder()
    {
        _import.Mode = ImportMode.Arr;
        _radarr.IsConfigured.Returns(true);
        _radarr.GetMovieAsync(693134, Arg.Any<CancellationToken>()).Returns(new ArrTitle(7, 693134, _root.Combine("movies", "Dune Part Two (2024)")));
        // Radarr "completes" the scan but leaves the file where it is (rejected).
        _radarr.ImportFolderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new ArrCommand(1, "completed", null));
        _radarr.RescanAsync(7, Arg.Any<CancellationToken>()).Returns(new ArrCommand(2, "completed", null));

        var result = await Create().ImportAsync(Movie(), default);

        Assert.True(result.Success, result.Detail);
        Assert.Equal(_root.Combine("movies", "Dune Part Two (2024)", "Dune - Part Two (2024).mkv"), result.FinalPath);
        Assert.True(File.Exists(result.FinalPath));
        await _radarr.Received(1).ImportFolderAsync(
            _root.Combine(".reelay-import", "Dune.Part.Two.2024.1080p.WEB-DL.AAC.H.264-Reelay"), Arg.Any<CancellationToken>());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root.Combine(".reelay-import")));
    }

    [Fact]
    public async Task Arr_AddFails_FallsBackToDirect()
    {
        _import.Mode = ImportMode.Arr;
        _radarr.IsConfigured.Returns(true);
        _radarr.GetMovieAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((ArrTitle?)null);
        _radarr.AddMovieAsync(Arg.Any<ArrAddRequest>(), Arg.Any<CancellationToken>())
            .Returns<ArrTitle?>(_ => throw new HttpRequestException("boom"));

        var result = await Create().ImportAsync(Movie(), default);

        Assert.True(result.Success, result.Detail);
        Assert.Equal(_root.Combine("movies", "Dune - Part Two (2024) [tmdbid-693134]", "Dune - Part Two (2024).mkv"), result.FinalPath);
        await _radarr.Received(1).AddMovieAsync(
            Arg.Is<ArrAddRequest>(a => a.RootFolderPath == _root.Combine("movies") && a.TmdbId == 693134
                                       && a.FolderName == "Dune - Part Two (2024) [tmdbid-693134]"), Arg.Any<CancellationToken>());
        await _radarr.DidNotReceive().ImportFolderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Arr_SuccessfulImport_SubtitlesFollowThePlacedFile_AndBazarrSearches()
    {
        _import.Mode = ImportMode.Arr;
        _import.ArrRootPath = "/data/media";
        _sonarr.IsConfigured.Returns(true);
        _bazarr.IsConfigured.Returns(true);
        _tmdb.IsConfigured.Returns(true);
        _tmdb.GetTvAsync(125988, Arg.Any<CancellationToken>())
            .Returns(new TmdbTv { Id = 125988, ExternalIds = new TmdbExternalIds { TvdbId = 403245 } });
        _sonarr.GetSeriesAsync(125988, 403245, Arg.Any<CancellationToken>()).Returns(new ArrTitle(3, 125988, "/data/media/shows/Silo"));

        var placed = _root.Combine("shows", "Silo", "Season 1", "Silo - S01E02 - Machinery.mkv");
        string? scanned = null;
        _sonarr.ImportFolderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Simulate Sonarr moving the video (and only the video) into its folder.
            scanned = call.Arg<string>();
            var local = PathMapper.ToLocal(scanned, _root.Path, "/data/media")!;
            var file = Directory.EnumerateFiles(local, "*.mkv").Single();
            Directory.CreateDirectory(Path.GetDirectoryName(placed)!);
            File.Move(file, placed);
            return new ArrCommand(5, "started", null);
        });
        _sonarr.GetCommandAsync(5, Arg.Any<CancellationToken>()).Returns(new ArrCommand(5, "completed", null));
        _sonarr.GetEpisodeAsync(3, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new ArrEpisode(77, 1, 2, 99, "/data/media/shows/Silo/Season 1/Silo - S01E02 - Machinery.mkv"));

        var result = await Create().ImportAsync(Episode(1, 2), default);

        Assert.True(result.Success, result.Detail);
        Assert.Equal(placed, result.FinalPath);
        Assert.Equal("/data/media/.reelay-import/Silo.S01E02.1080p.WEB-DL.AAC.H.264-Reelay", scanned);
        Assert.True(File.Exists(Path.ChangeExtension(placed, ".en.srt")));
        Assert.False(Directory.Exists(_root.Combine(".reelay-import", "Silo.S01E02.1080p.WEB-DL.AAC.H.264-Reelay")));
        await _bazarr.Received(1).SearchEpisodeAsync(3, 77, 99, Arg.Any<CancellationToken>());
        await _sonarr.DidNotReceive().AddSeriesAsync(Arg.Any<ArrAddRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Direct_ExistingFile_IsNotOverwritten_AndNamedInTheResult()
    {
        var existing = _root.WriteFile("movies/Dune - Part Two (2024) [tmdbid-693134]/Dune - Part Two (2024).mkv", "old");
        var item = Movie();

        var result = await Create().ImportAsync(item, default);

        Assert.False(result.Success);
        Assert.Equal(existing, result.ExistingFile);
        Assert.Equal("old", File.ReadAllText(existing));
        Assert.True(File.Exists(item.VideoPath));
    }

    [Fact]
    public async Task Direct_ExistingFile_IsReplaced_WhenTheJobAllowsIt()
    {
        var existing = _root.WriteFile("movies/Dune - Part Two (2024) [tmdbid-693134]/Dune - Part Two (2024).mkv", "old");
        var item = Movie();
        item.Job.ReplaceExisting = true;

        var result = await Create().ImportAsync(item, default);

        Assert.True(result.Success, result.Detail);
        Assert.Equal(existing, result.FinalPath);
        Assert.Equal("video", File.ReadAllText(existing));
    }

    [Fact]
    public async Task Arr_EpisodeSonarrHasAFileFor_IsNotHandedToSonarr()
    {
        _import.Mode = ImportMode.Arr;
        _import.ArrRootPath = "/data/media";
        _sonarr.IsConfigured.Returns(true);
        _sonarr.GetSeriesAsync(125988, null, Arg.Any<CancellationToken>()).Returns(new ArrTitle(3, 125988, "/data/media/shows/Silo"));
        _sonarr.GetEpisodesAsync(3, Arg.Any<CancellationToken>())
            .Returns([new ArrEpisode(77, 1, 2, 99, "/data/media/shows/Silo/Season 1/Silo - S01E02.mkv")]);

        var result = await Create().ImportAsync(Episode(1, 2), default);

        Assert.Equal(_root.Combine("shows", "Silo", "Season 1", "Silo - S01E02.mkv"), result.ExistingFile);
        await _sonarr.DidNotReceive().ImportFolderAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Arr_UntrackedFileInTheSonarrFolder_CountsAsExisting()
    {
        _import.Mode = ImportMode.Arr;
        _import.ArrRootPath = "/data/media";
        _sonarr.IsConfigured.Returns(true);
        _sonarr.GetSeriesAsync(125988, null, Arg.Any<CancellationToken>()).Returns(new ArrTitle(3, 125988, "/data/media/shows/Silo"));
        _sonarr.GetEpisodesAsync(3, Arg.Any<CancellationToken>()).Returns([]);
        var untracked = _root.WriteFile("shows/Silo/Season 1/Silo.S01E02.720p.WEB-DL.AAC.H.264-Reelay.mkv", "old");

        var result = await Create().ImportAsync(Episode(1, 2), default);

        Assert.Equal(untracked, result.ExistingFile);
        Assert.Equal("old", File.ReadAllText(untracked));
    }

    [Fact]
    public async Task TaggedFolderWithAnotherName_IsFoundAsExisting_AndReusedWhenReplacing()
    {
        var existing = _root.WriteFile("shows/Silo (old title) [tmdbid-125988]/Season 1/Silo S01E02.mkv", "old");

        var refused = await Create().ImportAsync(Episode(1, 2), default);
        Assert.Equal(existing, refused.ExistingFile);

        var item = Episode(1, 2);
        item.Job.ReplaceExisting = true;
        var result = await Create().ImportAsync(item, default);

        Assert.Equal(existing, result.FinalPath);
        Assert.Equal("video", File.ReadAllText(existing));
        Assert.False(Directory.Exists(_root.Combine("shows", "Silo (2023) [tmdbid-125988]")));
    }

    [Fact]
    public async Task MissingFile_Fails()
    {
        var item = Movie();
        File.Delete(item.VideoPath);

        var result = await Create().ImportAsync(item, default);

        Assert.False(result.Success);
    }
}
