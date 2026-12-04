using System.Text.Json.Serialization;

namespace Reelay.Integrations.Tmdb;

// Raw TMDB v3 shapes, as far as Reelay needs them. Deserialised with snake_case naming.

public sealed class TmdbSearchPage
{
    public List<TmdbSearchItem> Results { get; set; } = [];
}

/// <summary>Item of search/multi, search/movie, search/tv and find (movies have title/release_date, TV name/first_air_date).</summary>
public sealed class TmdbSearchItem
{
    public int Id { get; set; }
    public string? MediaType { get; set; }
    public string? Title { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? ReleaseDate { get; set; }
    public string? FirstAirDate { get; set; }
    public string? PosterPath { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }

    /// <summary>find: tv_episode_results carry the show id.</summary>
    public int? ShowId { get; set; }
}

public sealed class TmdbFindResult
{
    public List<TmdbSearchItem> MovieResults { get; set; } = [];
    public List<TmdbSearchItem> TvResults { get; set; } = [];
    public List<TmdbSearchItem> TvEpisodeResults { get; set; } = [];
}

public sealed class TmdbGenre
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class TmdbGenreList
{
    public List<TmdbGenre> Genres { get; set; } = [];
}

public sealed class TmdbExternalIds
{
    public string? ImdbId { get; set; }
    public int? TvdbId { get; set; }
}

public sealed class TmdbMovie
{
    public int Id { get; set; }
    public string? Title { get; set; }
    public string? Overview { get; set; }
    public string? ReleaseDate { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public int? Runtime { get; set; }
    public string? ImdbId { get; set; }
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
    public List<TmdbGenre> Genres { get; set; } = [];
    public TmdbExternalIds? ExternalIds { get; set; }
}

public sealed class TmdbTv
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    public string? FirstAirDate { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public List<int> EpisodeRunTime { get; set; } = [];
    public double? VoteAverage { get; set; }
    public int? VoteCount { get; set; }
    public List<TmdbGenre> Genres { get; set; } = [];
    public List<TmdbSeasonSummary> Seasons { get; set; } = [];
    public TmdbEpisode? LastEpisodeToAir { get; set; }
    public TmdbExternalIds? ExternalIds { get; set; }
}

public sealed class TmdbSeasonSummary
{
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public int EpisodeCount { get; set; }
    public string? AirDate { get; set; }
}

public sealed class TmdbSeason
{
    public int SeasonNumber { get; set; }
    public string? Name { get; set; }
    public List<TmdbEpisode> Episodes { get; set; } = [];
}

public sealed class TmdbEpisode
{
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string? Name { get; set; }
    public string? AirDate { get; set; }
    public int? Runtime { get; set; }
}

public sealed class TmdbConfiguration
{
    public TmdbImageConfiguration? Images { get; set; }
}

public sealed class TmdbImageConfiguration
{
    [JsonPropertyName("secure_base_url")]
    public string? SecureBaseUrl { get; set; }
}
