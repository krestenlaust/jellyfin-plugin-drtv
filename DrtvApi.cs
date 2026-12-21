using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Drtv;

public sealed class DrtvSeries
{
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Overview { get; set; }

    public int? Year { get; set; }

    public List<string> Genres { get; set; } = new();

    public string? PosterUrl { get; set; }

    public string? FanartUrl { get; set; }

    public List<DrtvSeason> Seasons { get; set; } = new();
}

public sealed class DrtvSeason
{
    public string Path { get; set; } = string.Empty;

    public int SeasonNumber { get; set; }

    public int? Year { get; set; }

    public List<DrtvEpisode> Episodes { get; set; } = new();
}

public sealed class DrtvEpisode
{
    public string Id { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Overview { get; set; }

    public int Number { get; set; }

    public int? DurationSeconds { get; set; }

    public string? ThumbUrl { get; set; }

    public DateTime? Aired { get; set; }

    public int? Year { get; set; }
}

public sealed class DrtvMovie
{
    public string Id { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Overview { get; set; }

    public int? Year { get; set; }

    public int? DurationSeconds { get; set; }

    public DateTime? Aired { get; set; }

    public List<string> Genres { get; set; } = new();

    public string? PosterUrl { get; set; }

    public string? FanartUrl { get; set; }

    public string? ThumbUrl { get; set; }
}

public sealed class DrtvClient : IDisposable
{
    private const string ApiBase = "https://production-cdn.dr-massive.com/api/page";
    private static readonly Regex IdSuffix = new(@"_(\d+)$", RegexOptions.Compiled);
    private static readonly Regex ItemPathPattern = new(@"^/(serie|program|film|movie)/[\w-]+_\d+$", RegexOptions.Compiled);
    private static readonly Regex LeadingEpisodeNumber = new(@"^\d+\.\s*", RegexOptions.Compiled);

    private readonly HttpClient _http;

    public DrtvClient()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public static string? TryGetItemPath(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var path = url.Trim().TrimEnd('/');
        var queryIndex = path.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = path.Substring(0, queryIndex);
        }

        var schemeIndex = path.IndexOf("://", StringComparison.Ordinal);
        if (schemeIndex >= 0)
        {
            var slashIndex = path.IndexOf('/', schemeIndex + 3);
            path = slashIndex >= 0 ? path.Substring(slashIndex) : string.Empty;
        }

        var drtvIndex = path.IndexOf("/drtv/", StringComparison.OrdinalIgnoreCase);
        if (drtvIndex >= 0)
        {
            path = path.Substring(drtvIndex + 5);
        }

        return ItemPathPattern.IsMatch(path) ? path : null;
    }

    public static string? GetIdFromPath(string path)
    {
        var match = IdSuffix.Match(path.TrimEnd('/'));
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string ResizeImage(string url, int width, int height)
    {
        url = Regex.Replace(url, @"Width=\d+", $"Width={width}");
        url = Regex.Replace(url, @"Height=\d+", $"Height={height}");
        return url;
    }

    public async Task<DrtvSeries> GetSeriesAsync(string seriesPath, CancellationToken cancellationToken)
    {
        var item = await GetPageItemAsync(seriesPath, cancellationToken).ConfigureAwait(false);
        var show = item.TryGetProperty("show", out var showElement) && showElement.ValueKind == JsonValueKind.Object
            ? showElement
            : item;

        var series = new DrtvSeries
        {
            Id = GetIdFromPath(seriesPath) ?? string.Empty,
            Title = Str(show, "title") ?? Str(item, "title") ?? "DRTV",
            Overview = CleanOverview(Str(show, "shortDescription") ?? Str(show, "description") ?? Str(item, "shortDescription") ?? Str(item, "description")),
            Year = Int(show, "releaseYear") ?? Int(item, "releaseYear"),
            PosterUrl = ImageUrl(show, "poster") ?? ImageUrl(show, "tile"),
            FanartUrl = ImageUrl(show, "wallpaper") ?? ImageUrl(show, "tile"),
            Genres = StringList(show, "genres")
        };

        if (show.TryGetProperty("seasons", out var seasons)
            && seasons.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            var fallback = 1;
            foreach (var seasonElement in items.EnumerateArray())
            {
                var path = Str(seasonElement, "path");
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                var number = Int(seasonElement, "seasonNumber") ?? fallback;
                series.Seasons.Add(new DrtvSeason
                {
                    Path = path,
                    SeasonNumber = number,
                    Year = Int(seasonElement, "releaseYear")
                });
                fallback++;
            }
        }

        return series;
    }

    public async Task LoadSeasonEpisodesAsync(DrtvSeason season, CancellationToken cancellationToken)
    {
        var item = await GetPageItemAsync(season.Path, cancellationToken).ConfigureAwait(false);
        season.SeasonNumber = Int(item, "seasonNumber") ?? season.SeasonNumber;
        season.Year = Int(item, "releaseYear") ?? season.Year;
        season.Episodes.Clear();

        if (!item.TryGetProperty("episodes", out var episodes)
            || !episodes.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var fallback = 1;
        foreach (var episodeElement in items.EnumerateArray())
        {
            var path = Str(episodeElement, "path");
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            var id = GetIdFromPath(path);
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var number = Int(episodeElement, "episodeNumber") ?? fallback;
            season.Episodes.Add(new DrtvEpisode
            {
                Id = id,
                Path = path,
                Number = number,
                Title = CleanTitle(Str(episodeElement, "contextualTitle"), Str(episodeElement, "episodeName"), Str(episodeElement, "title")),
                Overview = CleanOverview(Str(episodeElement, "shortDescription") ?? Str(episodeElement, "description")),
                DurationSeconds = Int(episodeElement, "duration"),
                ThumbUrl = ImageUrl(episodeElement, "tile"),
                Year = Int(episodeElement, "releaseYear")
            });
            fallback++;
        }
    }

    public async Task EnrichEpisodeAsync(DrtvEpisode episode, CancellationToken cancellationToken)
    {
        var item = await GetPageItemAsync(episode.Path, cancellationToken).ConfigureAwait(false);

        var detailTitle = CleanTitle(Str(item, "contextualTitle"), Str(item, "episodeName"), Str(item, "title"));
        if (!string.IsNullOrWhiteSpace(detailTitle))
        {
            episode.Title = detailTitle;
        }

        episode.Overview = CleanOverview(Str(item, "shortDescription") ?? Str(item, "description")) ?? episode.Overview;
        episode.DurationSeconds = Int(item, "duration") ?? episode.DurationSeconds;
        episode.Number = Int(item, "episodeNumber") ?? episode.Number;
        episode.ThumbUrl = ImageUrl(item, "tile") ?? episode.ThumbUrl;
        episode.Year = Int(item, "releaseYear") ?? episode.Year;

        if (item.TryGetProperty("customFields", out var customFields)
            && customFields.ValueKind == JsonValueKind.Object
            && customFields.TryGetProperty("AvailableFrom", out var availableFrom)
            && availableFrom.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                availableFrom.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var aired))
        {
            episode.Aired = aired.UtcDateTime;
        }
    }

    public async Task<DrtvMovie> GetMovieAsync(string path, CancellationToken cancellationToken)
    {
        var item = await GetPageItemAsync(path, cancellationToken).ConfigureAwait(false);
        var movie = new DrtvMovie
        {
            Id = GetIdFromPath(path) ?? string.Empty,
            Path = path,
            Title = CleanTitle(Str(item, "title"), Str(item, "contextualTitle")),
            Overview = CleanOverview(Str(item, "shortDescription") ?? Str(item, "description")),
            Year = Int(item, "releaseYear"),
            DurationSeconds = Int(item, "duration"),
            Genres = StringList(item, "genres"),
            PosterUrl = ImageUrl(item, "poster") ?? ImageUrl(item, "tile"),
            FanartUrl = ImageUrl(item, "wallpaper") ?? ImageUrl(item, "tile"),
            ThumbUrl = ImageUrl(item, "tile")
        };

        if (item.TryGetProperty("customFields", out var customFields)
            && customFields.ValueKind == JsonValueKind.Object
            && customFields.TryGetProperty("AvailableFrom", out var availableFrom)
            && availableFrom.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                availableFrom.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var aired))
        {
            movie.Aired = aired.UtcDateTime;
        }

        return movie;
    }

    public async Task<byte[]?> DownloadBytesAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<JsonElement> GetPageItemAsync(string path, CancellationToken cancellationToken)
    {
        var url = $"{ApiBase}?device=web_browser&item_detail_expand=all&lang=da&max_list_prefetch=3&path={path}";
        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.TryGetProperty("entries", out var entries)
            && entries.ValueKind == JsonValueKind.Array
            && entries.GetArrayLength() > 0
            && entries[0].TryGetProperty("item", out var item)
            && item.ValueKind == JsonValueKind.Object)
        {
            return item.Clone();
        }

        throw new InvalidOperationException($"No item found in DRTV page response for {path}");
    }

    private static string? Str(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            var str = value.GetString();
            return string.IsNullOrWhiteSpace(str) ? null : str;
        }

        return null;
    }

    private static int? Int(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? ImageUrl(JsonElement element, string imageType)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("images", out var images)
            && images.ValueKind == JsonValueKind.Object)
        {
            return Str(images, imageType);
        }

        return null;
    }

    private static List<string> StringList(JsonElement element, string name)
    {
        var result = new List<string>();
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var entry in array.EnumerateArray())
        {
            var value = entry.ValueKind switch
            {
                JsonValueKind.String => entry.GetString(),
                JsonValueKind.Object => Str(entry, "title") ?? Str(entry, "name"),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value)
                && !string.Equals(value, "ukendt", StringComparison.OrdinalIgnoreCase)
                && !result.Contains(value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static string? CleanOverview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .OrderByDescending(l => l.Length)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(line) ? null : Regex.Replace(line, @"\s+", " ");
    }

    private static string CleanTitle(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var cleaned = LeadingEpisodeNumber.Replace(candidate, string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
        }

        return "Episode";
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
