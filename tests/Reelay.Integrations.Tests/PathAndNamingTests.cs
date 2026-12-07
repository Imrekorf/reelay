using Reelay.Core.Options;
using Reelay.Core.Services;
using Reelay.Integrations.Library;

namespace Reelay.Integrations.Tests;

public class PathMapperTests
{
    [Fact]
    public void NoRemoteRoot_PosixRootWithBackslashes_UsesForwardSlashes() =>
        // What Path.Combine("/media", ".import", "Silo") gives on Windows.
        Assert.Equal("/media/.import/Silo.S01E05", PathMapper.ToRemote(@"/media\.import\Silo.S01E05", "/media", ""));

    [Fact]
    public void NoRemoteRoot_LeadingBackslash_UsesForwardSlashes() =>
        Assert.Equal("/media/.import/Silo.S01E05", PathMapper.ToRemote(@"\media\.import\Silo.S01E05", "/media", null));

    [Fact]
    public void RemoteRoot_ReplacesTheLibraryRoot() =>
        Assert.Equal("/data/media/.import/Silo.S01E05", PathMapper.ToRemote("/media/.import/Silo.S01E05", "/media", "/data/media/"));

    [Fact]
    public void RootFolder_BelowLibrary_IsMapped() =>
        Assert.Equal("/data/media/shows", PathMapper.ToRemoteBelowRoot("/media/shows", "/media", "/data/media"));

    [Fact]
    public void RootFolder_OutsideLibrary_IsNull() =>
        Assert.Null(PathMapper.ToRemoteBelowRoot("/other/movies", "/media", ""));

    [Fact]
    public void ToLocal_IsTheReverse()
    {
        Assert.Equal(Path.Combine("/media", "movies", "Dune (2021)"), PathMapper.ToLocal("/data/media/movies/Dune (2021)", "/media", "/data/media"));
        Assert.Null(PathMapper.ToLocal("/elsewhere/movies/Dune (2021)", "/media", "/data/media"));
        Assert.Equal("/x/y", PathMapper.ToLocal("/x/y", "/media", null));
    }
}

public class NamingTests
{
    private static MediaFileInfo Info(int w, int h, string? v = "h264", string? a = "aac") =>
        new(TimeSpan.FromMinutes(100), w, h, v, a, ["en"], 1000);

    [Theory]
    [InlineData("Dune: Part Two", "Dune - Part Two")]
    [InlineData("What If...?", "What If")]
    [InlineData("AC/DC <Live> \"x\"", "ACDC Live x")]
    [InlineData("  spaced   out  ", "spaced out")]
    [InlineData("CON", "_CON")]
    [InlineData("???", "Unknown")]
    [InlineData("", "Unknown")]
    public void Sanitize_IsSafeOnEveryOs(string input, string expected) => Assert.Equal(expected, FileNames.Sanitize(input));

    [Fact]
    public void Sanitize_CapsTheLength() => Assert.True(FileNames.Sanitize(new string('a', 500)).Length <= 200);

    [Fact]
    public void ReleaseName_Movie() =>
        Assert.Equal("Dune.Part.Two.2024.1080p.WEB-DL.AAC.H.264-Reelay",
            ReleaseName.ForMovie("Dune: Part Two", 2024, Info(1920, 800), "Reelay"));

    [Fact]
    public void ReleaseName_Episode_LeavesOutTheYear() =>
        Assert.Equal("Greys.Anatomy.S01E02.720p.WEB-DL.DDP.H.265-My",
            ReleaseName.ForEpisode("Grey's Anatomy", 1, 2, Info(1280, 720, "hevc", "eac3"), "My-"));

    [Fact]
    public void ReleaseName_UnknownCodecsAndSize()
    {
        var info = new MediaFileInfo(TimeSpan.Zero, null, null, null, null, [], 0);
        Assert.Equal("Tom.and.Jerry.480p.WEB-DL", ReleaseName.ForMovie("Tom & Jerry", null, info, null));
    }

    [Fact]
    public void MediaPaths_UseJellyfinNaming()
    {
        var paths = new MediaPaths(new LibraryOptions { RootPath = "/media", MoviesFolder = "movies", ShowsFolder = "/tv" });

        Assert.Equal(Path.Combine("/media", "movies", "Dune - Part Two (2024) [tmdbid-693134]"), paths.MovieFolder("Dune: Part Two", 2024, 693134));
        Assert.Equal(Path.Combine("/tv", "Silo (2023) [tmdbid-125988]"), paths.ShowFolder("Silo", 2023, 125988));
        Assert.Equal("Silo S01E02", MediaPaths.EpisodeFileName("Silo", 1, 2));
        Assert.Equal("Dune (2021)", MediaPaths.MovieFileName("Dune", 2021));
    }

    [Fact]
    public void FindOrNameSeasonFolder_ReusesAnExistingFolder()
    {
        using var root = new TempFolder();
        Directory.CreateDirectory(root.Combine("Show", "Season 1"));

        Assert.Equal(root.Combine("Show", "Season 1"), MediaPaths.FindOrNameSeasonFolder(root.Combine("Show"), 1));
        Assert.Equal(root.Combine("Show", "Season 02"), MediaPaths.FindOrNameSeasonFolder(root.Combine("Show"), 2));
    }

    [Fact]
    public void FindEpisodeVideo_DoesNotConfuseE01WithE010()
    {
        using var root = new TempFolder();
        root.WriteFile("Show/Season 01/Show S01E010.mkv");
        var wanted = root.WriteFile("Show/Season 01/Show.S01E01.1080p.WEB-DL-Reelay.mkv");

        Assert.Equal(wanted, MediaPaths.FindEpisodeVideo(root.Combine("Show"), 1, 1));
    }

    [Fact]
    public void FindTaggedFolder_MatchesTheIdNotAPrefixOfIt_InEitherJellyfinSpelling()
    {
        using var root = new TempFolder();
        Directory.CreateDirectory(root.Combine("Old Name [tmdbid-1234]"));
        var wanted = root.Combine("Pride & Prejudice [TMDBID=123]");
        Directory.CreateDirectory(wanted);

        Assert.Equal(wanted, MediaPaths.FindTaggedFolder(root.Path, 123));
        Assert.Null(MediaPaths.FindTaggedFolder(root.Path, 12));
        Assert.Null(MediaPaths.FindTaggedFolder(root.Combine("missing"), 123));
    }

    [Fact]
    public void FindEpisodeVideos_ReadsEveryTag_IncludingMultiEpisodeFiles()
    {
        using var root = new TempFolder();
        var pilot = root.WriteFile("Show/Season 01/Show - S01E01E02 - Pilot.mkv");
        var third = root.WriteFile("Show/Season 01/show.s01e03.720p.mp4");
        root.WriteFile("Show/Season 01/Show S01E04.en.srt");

        var found = MediaPaths.FindEpisodeVideos(root.Combine("Show"));

        Assert.Equal(3, found.Count);
        Assert.Equal(pilot, found[new LibraryItem(1, 1)]);
        Assert.Equal(pilot, found[new LibraryItem(1, 2)]);
        Assert.Equal(third, found[new LibraryItem(1, 3)]);
    }
}
