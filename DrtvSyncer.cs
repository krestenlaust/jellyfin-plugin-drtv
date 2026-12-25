using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Drtv;

public sealed class DrtvSyncer
{
    private static readonly SemaphoreSlim SyncLock = new(1, 1);
    private static readonly Regex UrlIdSuffix = new(@"_(\d+)$", RegexOptions.Compiled);
    private static readonly HashSet<string> ManagedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".strm", ".nfo", ".jpg", ".jpeg", ".png", ".vtt", ".srt"
    };

    private static readonly MetadataField[] SeriesLockedFields = { MetadataField.Name, MetadataField.Overview, MetadataField.Studios };
    private static readonly MetadataField[] MovieLockedFields = { MetadataField.Name, MetadataField.Overview, MetadataField.Studios };
    private static readonly MetadataField[] EpisodeLockedFields = { MetadataField.Name, MetadataField.Overview };

    private readonly ILogger _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IProviderManager _providerManager;
    private readonly IDirectoryService _directoryService;

    public DrtvSyncer(
        ILogger logger,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IProviderManager providerManager,
        IDirectoryService directoryService)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _providerManager = providerManager;
        _directoryService = directoryService;
    }

    private sealed class SyncState
    {
        public Dictionary<string, ItemState> Items { get; set; } = new();

        public Dictionary<string, string> NfoHashes { get; set; } = new();
    }

    private sealed class ItemState
    {
        public string Folder { get; set; } = string.Empty;
    }

    public async Task SyncAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SyncInternalAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            SyncLock.Release();
        }
    }

    private async Task EnsureLibraryAsync(string libraryPath)
    {
        var normalized = libraryPath.TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            foreach (var folder in _libraryManager.GetVirtualFolders())
            {
                foreach (var location in folder.Locations ?? Array.Empty<string>())
                {
                    if (!string.Equals(Path.GetFullPath(location).TrimEnd(Path.DirectorySeparatorChar), normalized, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (folder.CollectionType != CollectionTypeOptions.mixed)
                    {
                        _logger.LogWarning("DRTV: library {Library} uses {Path} but is not a \"Mixed movies and shows\" library", folder.Name, libraryPath);
                    }

                    return;
                }
            }

            await _libraryManager.AddVirtualFolder("DRTV", CollectionTypeOptions.mixed, new LibraryOptions
            {
                PathInfos = new[] { new MediaPathInfo(libraryPath) }
            }, true).ConfigureAwait(false);
            _logger.LogInformation("DRTV: created library DRTV for {Path}", libraryPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DRTV: could not create a library for {Path}", libraryPath);
        }
    }

    private async Task SyncInternalAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        var libraryPath = config.LibraryPath?.Trim();
        if (string.IsNullOrWhiteSpace(libraryPath))
        {
            _logger.LogWarning("DRTV: no library path configured, skipping sync");
            return;
        }

        libraryPath = Path.GetFullPath(libraryPath);
        Directory.CreateDirectory(libraryPath);
        await EnsureLibraryAsync(libraryPath).ConfigureAwait(false);
        var statePath = Path.Combine(libraryPath, ".drtv-state.json");
        var state = LoadState(statePath);
        var changedPaths = new List<string>();
        var configuredIds = new HashSet<string>(StringComparer.Ordinal);
        var urls = config.Urls?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? new List<string>();
        var index = 0;

        using var client = new DrtvClient();
        foreach (var rawUrl in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemPath = DrtvClient.TryGetItemPath(rawUrl);
            var id = itemPath is null ? null : DrtvClient.GetIdFromPath(itemPath);
            if (itemPath is null || string.IsNullOrEmpty(id))
            {
                _logger.LogWarning("DRTV: ignoring invalid item URL {Url}", rawUrl);
                continue;
            }

            if (!configuredIds.Add(id))
            {
                continue;
            }

            try
            {
                if (itemPath.StartsWith("/serie/", StringComparison.OrdinalIgnoreCase))
                {
                    await SyncSeriesAsync(client, libraryPath, state, itemPath, id, changedPaths, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await SyncMovieAsync(client, libraryPath, state, itemPath, id, changedPaths, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DRTV: failed to sync item {Url}", rawUrl);
            }

            index++;
            progress.Report(95.0 * index / Math.Max(1, urls.Count));
        }

        foreach (var (id, itemState) in state.Items.ToList())
        {
            if (configuredIds.Contains(id))
            {
                continue;
            }

            var folder = Path.Combine(libraryPath, itemState.Folder);
            if (Directory.Exists(folder) && IsInsideLibrary(libraryPath, folder))
            {
                var removed = DeleteFolder(folder);
                changedPaths.Add(folder);
                _logger.LogInformation("DRTV: removed de-selected item, deleted {Count} files from {Folder}", removed, folder);
            }

            foreach (var hashPath in state.NfoHashes.Keys
                         .Where(k => k.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                         .ToList())
            {
                state.NfoHashes.Remove(hashPath);
            }

            state.Items.Remove(id);
        }

        SaveState(statePath, state);

        foreach (var changed in changedPaths)
        {
            _libraryMonitor.ReportFileSystemChanged(changed);
        }

        if (changedPaths.Count > 0)
        {
            _libraryManager.QueueLibraryScan();
        }

        _logger.LogInformation("DRTV: sync finished, {Count} changes", changedPaths.Count);
        progress.Report(100);
    }

    private async Task SyncSeriesAsync(
        DrtvClient client,
        string libraryPath,
        SyncState state,
        string seriesPath,
        string id,
        List<string> changedPaths,
        CancellationToken cancellationToken)
    {
        var series = await client.GetSeriesAsync(seriesPath, cancellationToken).ConfigureAwait(false);
        series.Id = id;

        var desiredFolder = SanitizeName(series.Title, 120);
        if (string.IsNullOrEmpty(desiredFolder))
        {
            desiredFolder = "DRTV " + id;
        }

        var seriesDir = PrepareItemFolder(libraryPath, state, id, desiredFolder, changedPaths);

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tvshow.nfo", "poster.jpg", "fanart.jpg" };

        var nfoPath = Path.Combine(seriesDir, "tvshow.nfo");
        WriteNfoIfChanged(nfoPath, BuildSeriesNfo(series), state, changedPaths);

        await SyncImageAsync(client, series.PosterUrl, Path.Combine(seriesDir, "poster.jpg"), 800, 1200, changedPaths, cancellationToken).ConfigureAwait(false);
        await SyncImageAsync(client, series.FanartUrl, Path.Combine(seriesDir, "fanart.jpg"), 1280, 720, changedPaths, cancellationToken).ConfigureAwait(false);

        var existing = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var strm in Directory.EnumerateFiles(seriesDir, "*.strm", SearchOption.AllDirectories))
        {
            var episodeId = ExtractEpisodeId(ReadFirstLine(strm));
            if (!string.IsNullOrEmpty(episodeId) && !existing.ContainsKey(episodeId))
            {
                existing[episodeId] = Path.GetRelativePath(seriesDir, strm);
            }
        }

        foreach (var season in series.Seasons.OrderBy(s => s.SeasonNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await client.LoadSeasonEpisodesAsync(season, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DRTV: failed to load season {Season} of {Series}", season.Path, series.Title);
                continue;
            }

            foreach (var episode in season.Episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (existing.Remove(episode.Id, out var existingRel))
                {
                    var existingBase = Path.ChangeExtension(existingRel, null)!.Replace('\\', '/');
                    expected.Add(existingRel.Replace('\\', '/'));
                    expected.Add(existingBase + ".nfo");
                    expected.Add(existingBase + "-thumb.jpg");
                    expected.Add(existingBase + ".da.vtt");
                    var existingSubtitle = Path.Combine(seriesDir, existingBase + ".da.vtt");
                    if (WriteTextIfChanged(existingSubtitle, "WEBVTT\n"))
                    {
                        changedPaths.Add(existingSubtitle);
                    }

                    var existingNfo = Path.Combine(seriesDir, existingBase + ".nfo");
                    if (File.Exists(existingNfo) && File.ReadAllText(existingNfo).Contains("lockdata", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            await client.EnrichEpisodeAsync(episode, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogDebug(ex, "DRTV: failed to load episode details for {Episode}", episode.Path);
                        }

                        WriteNfoIfChanged(existingNfo, BuildEpisodeNfo(series, season, episode), state, changedPaths);
                    }

                    await SyncLibraryItemAsync(Path.Combine(seriesDir, existingRel), false, episode.Overview, EpisodeLockedFields, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await client.EnrichEpisodeAsync(episode, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "DRTV: failed to load episode details for {Episode}", episode.Path);
                }

                var seasonFolder = $"Season {season.SeasonNumber}";
                var safeTitle = SanitizeName(episode.Title, 80);
                if (string.IsNullOrEmpty(safeTitle))
                {
                    safeTitle = "Episode " + episode.Number;
                }

                var fileBase = $"S{season.SeasonNumber}E{episode.Number:00} - {safeTitle}";
                var targetDir = Path.Combine(seriesDir, seasonFolder);
                Directory.CreateDirectory(targetDir);

                var strmPath = Path.Combine(targetDir, fileBase + ".strm");
                if (WriteTextIfChanged(strmPath, ToDrtvUrl(episode.Path) + "\n"))
                {
                    changedPaths.Add(strmPath);
                }

                var episodeNfoPath = Path.Combine(targetDir, fileBase + ".nfo");
                WriteNfoIfChanged(episodeNfoPath, BuildEpisodeNfo(series, season, episode), state, changedPaths);

                var episodeSubtitlePath = Path.Combine(targetDir, fileBase + ".da.vtt");
                if (WriteTextIfChanged(episodeSubtitlePath, "WEBVTT\n"))
                {
                    changedPaths.Add(episodeSubtitlePath);
                }

                expected.Add($"{seasonFolder}/{fileBase}.strm");
                expected.Add($"{seasonFolder}/{fileBase}.nfo");
                expected.Add($"{seasonFolder}/{fileBase}.da.vtt");

                if (!string.IsNullOrEmpty(episode.ThumbUrl))
                {
                    var thumbPath = Path.Combine(targetDir, fileBase + "-thumb.jpg");
                    var bytes = await client.DownloadBytesAsync(
                        DrtvClient.ResizeImage(episode.ThumbUrl, 640, 360),
                        cancellationToken).ConfigureAwait(false);
                    if (bytes is not null)
                    {
                        if (WriteBytesIfChanged(thumbPath, bytes))
                        {
                            changedPaths.Add(thumbPath);
                        }

                        expected.Add($"{seasonFolder}/{fileBase}-thumb.jpg");
                    }
                }

                _logger.LogInformation("DRTV: added {Series} S{Season}E{Episode} {Title}", series.Title, season.SeasonNumber, episode.Number, episode.Title);
            }
        }

        PruneItemFolder(seriesDir, expected, changedPaths);
        await SyncLibraryItemAsync(seriesDir, true, series.Overview, SeriesLockedFields, cancellationToken).ConfigureAwait(false);
    }

    private async Task SyncMovieAsync(
        DrtvClient client,
        string libraryPath,
        SyncState state,
        string moviePath,
        string id,
        List<string> changedPaths,
        CancellationToken cancellationToken)
    {
        var movie = await client.GetMovieAsync(moviePath, cancellationToken).ConfigureAwait(false);
        movie.Id = id;

        var displayName = SanitizeName(movie.Title, 100);
        if (string.IsNullOrEmpty(displayName))
        {
            displayName = "DRTV " + id;
        }

        var desiredFolder = movie.Year.HasValue ? $"{displayName} ({movie.Year.Value})" : displayName;
        var movieDir = PrepareItemFolder(libraryPath, state, id, desiredFolder, changedPaths);
        var fileBase = Path.GetFileName(movieDir);

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            fileBase + ".strm",
            fileBase + ".nfo",
            fileBase + ".da.vtt",
            "poster.jpg",
            "fanart.jpg"
        };

        var strmPath = Path.Combine(movieDir, fileBase + ".strm");
        if (WriteTextIfChanged(strmPath, ToDrtvUrl(movie.Path) + "\n"))
        {
            changedPaths.Add(strmPath);
        }

        var movieSubtitlePath = Path.Combine(movieDir, fileBase + ".da.vtt");
        if (WriteTextIfChanged(movieSubtitlePath, "WEBVTT\n"))
        {
            changedPaths.Add(movieSubtitlePath);
        }

        var nfoPath = Path.Combine(movieDir, fileBase + ".nfo");
        WriteNfoIfChanged(nfoPath, BuildMovieNfo(movie), state, changedPaths);

        await SyncImageAsync(client, movie.PosterUrl, Path.Combine(movieDir, "poster.jpg"), 800, 1200, changedPaths, cancellationToken).ConfigureAwait(false);
        await SyncImageAsync(client, movie.FanartUrl, Path.Combine(movieDir, "fanart.jpg"), 1280, 720, changedPaths, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(movie.ThumbUrl))
        {
            var thumbPath = Path.Combine(movieDir, fileBase + "-thumb.jpg");
            var bytes = await client.DownloadBytesAsync(
                DrtvClient.ResizeImage(movie.ThumbUrl, 640, 360),
                cancellationToken).ConfigureAwait(false);
            if (bytes is not null)
            {
                if (WriteBytesIfChanged(thumbPath, bytes))
                {
                    changedPaths.Add(thumbPath);
                }

                expected.Add(fileBase + "-thumb.jpg");
            }
        }

        _logger.LogInformation("DRTV: synced movie {Title}", movie.Title);
        PruneItemFolder(movieDir, expected, changedPaths);
        await SyncLibraryItemAsync(strmPath, false, movie.Overview, MovieLockedFields, cancellationToken).ConfigureAwait(false);
    }

    private string PrepareItemFolder(
        string libraryPath,
        SyncState state,
        string id,
        string desiredFolder,
        List<string> changedPaths)
    {
        state.Items.TryGetValue(id, out var itemState);
        var folderName = itemState?.Folder;
        if (!string.IsNullOrEmpty(folderName)
            && !string.Equals(folderName, desiredFolder, StringComparison.Ordinal))
        {
            var oldDir = Path.Combine(libraryPath, folderName);
            var newDir = Path.Combine(libraryPath, desiredFolder);
            if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
            {
                Directory.Move(oldDir, newDir);
                changedPaths.Add(newDir);
                _logger.LogInformation("DRTV: renamed folder {Old} to {New}", oldDir, newDir);
            }
            else
            {
                desiredFolder = folderName;
            }
        }
        else if (string.IsNullOrEmpty(folderName) && Directory.Exists(Path.Combine(libraryPath, desiredFolder)))
        {
            desiredFolder += " (" + id + ")";
        }

        var itemDir = Path.Combine(libraryPath, desiredFolder);
        if (!IsInsideLibrary(libraryPath, itemDir))
        {
            throw new InvalidOperationException($"Refusing to write outside library path: {itemDir}");
        }

        if (!Directory.Exists(itemDir))
        {
            Directory.CreateDirectory(itemDir);
            changedPaths.Add(itemDir);
        }

        state.Items[id] = new ItemState { Folder = desiredFolder };
        return itemDir;
    }

    private void PruneItemFolder(string itemDir, HashSet<string> expected, List<string> changedPaths)
    {
        foreach (var file in Directory.EnumerateFiles(itemDir, "*", SearchOption.AllDirectories).ToList())
        {
            var relative = Path.GetRelativePath(itemDir, file).Replace('\\', '/');
            if (expected.Contains(relative))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            if (name.StartsWith(".", StringComparison.Ordinal) || !ManagedExtensions.Contains(Path.GetExtension(file)))
            {
                continue;
            }

            File.Delete(file);
            changedPaths.Add(file);
            _logger.LogInformation("DRTV: removed stale file {File}", file);
        }

        foreach (var subdirectory in Directory.EnumerateDirectories(itemDir, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(subdirectory).Any())
            {
                Directory.Delete(subdirectory);
            }
        }
    }

    private static string ToDrtvUrl(string path)
    {
        var normalized = path.StartsWith('/') ? path : "/" + path;
        return "https://www.dr.dk" + (normalized.StartsWith("/drtv/", StringComparison.OrdinalIgnoreCase) ? normalized : "/drtv" + normalized);
    }

    private async Task SyncImageAsync(
        DrtvClient client,
        string? url,
        string path,
        int width,
        int height,
        List<string> changedPaths,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        var bytes = await client.DownloadBytesAsync(DrtvClient.ResizeImage(url, width, height), cancellationToken).ConfigureAwait(false);
        if (bytes is not null && WriteBytesIfChanged(path, bytes))
        {
            changedPaths.Add(path);
        }
    }

    private async Task SyncLibraryItemAsync(
        string path,
        bool isFolder,
        string? overview,
        MetadataField[] lockedFields,
        CancellationToken cancellationToken)
    {
        var item = _libraryManager.FindByPath(path, isFolder);
        if (item is null)
        {
            return;
        }

        var changed = false;
        if (item.IsLocked)
        {
            item.IsLocked = false;
            changed = true;
        }

        if (!item.LockedFields.SequenceEqual(lockedFields))
        {
            item.LockedFields = lockedFields;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(overview) && !string.Equals(item.Overview, overview, StringComparison.Ordinal))
        {
            item.Overview = overview;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        await _libraryManager.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        var options = new MetadataRefreshOptions(_directoryService)
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.None,
            ReplaceAllMetadata = false,
            ReplaceAllImages = false
        };
        _providerManager.QueueRefresh(item.Id, options, RefreshPriority.High);
        _logger.LogInformation("DRTV: unlocked metadata for {Item}", item.Name);
    }

    private static string? ExtractEpisodeId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var path = url.Trim();
        var queryIndex = path.IndexOf('?');
        if (queryIndex >= 0)
        {
            path = path.Substring(0, queryIndex);
        }

        var match = UrlIdSuffix.Match(path.TrimEnd('/'));
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ReadFirstLine(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            return reader.ReadLine();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string BuildSeriesNfo(DrtvSeries series)
    {
        var root = new XElement("tvshow",
            new XElement("title", series.Title),
            new XElement("language", "da"));

        if (!string.IsNullOrWhiteSpace(series.Overview))
        {
            root.Add(new XElement("plot", series.Overview));
        }

        if (series.Year.HasValue)
        {
            root.Add(new XElement("year", series.Year.Value));
        }

        foreach (var genre in series.Genres)
        {
            root.Add(new XElement("genre", genre));
        }

        root.Add(new XElement("studio", "DR"));
        root.Add(new XElement("uniqueid", new XAttribute("type", "drtv"), new XAttribute("default", "true"), series.Id));
        root.Add(new XElement("lockedfields", "Name|Overview|Studios"));

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root;
    }

    private static string BuildMovieNfo(DrtvMovie movie)
    {
        var root = new XElement("movie",
            new XElement("title", movie.Title),
            new XElement("language", "da"));

        if (!string.IsNullOrWhiteSpace(movie.Overview))
        {
            root.Add(new XElement("plot", movie.Overview));
        }

        if (movie.Year.HasValue)
        {
            root.Add(new XElement("year", movie.Year.Value));
        }

        if (movie.Aired.HasValue)
        {
            root.Add(new XElement("premiered", movie.Aired.Value.ToString("yyyy-MM-dd")));
        }

        if (movie.DurationSeconds is > 0)
        {
            root.Add(new XElement("runtime", Math.Max(1, (int)Math.Round(movie.DurationSeconds.Value / 60.0))));
        }

        foreach (var genre in movie.Genres)
        {
            root.Add(new XElement("genre", genre));
        }

        root.Add(new XElement("studio", "DR"));
        root.Add(new XElement("uniqueid", new XAttribute("type", "drtv"), new XAttribute("default", "true"), movie.Id));
        root.Add(new XElement("lockedfields", "Name|Overview|Studios"));

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root;
    }

    private static string BuildEpisodeNfo(DrtvSeries series, DrtvSeason season, DrtvEpisode episode)
    {
        var root = new XElement("episodedetails",
            new XElement("title", episode.Title),
            new XElement("showtitle", series.Title),
            new XElement("season", season.SeasonNumber),
            new XElement("episode", episode.Number));

        if (!string.IsNullOrWhiteSpace(episode.Overview))
        {
            root.Add(new XElement("plot", episode.Overview));
        }

        if (episode.Aired.HasValue)
        {
            root.Add(new XElement("aired", episode.Aired.Value.ToString("yyyy-MM-dd")));
        }

        if (episode.DurationSeconds is > 0)
        {
            root.Add(new XElement("runtime", Math.Max(1, (int)Math.Round(episode.DurationSeconds.Value / 60.0))));
        }

        if (episode.Year.HasValue)
        {
            root.Add(new XElement("year", episode.Year.Value));
        }

        root.Add(new XElement("language", "da"));
        root.Add(new XElement("uniqueid", new XAttribute("type", "drtv"), new XAttribute("default", "true"), episode.Id));
        root.Add(new XElement("lockedfields", "Name|Overview"));

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root;
    }

    private static string SanitizeName(string input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            builder.Append(char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 ? ' ' : ch);
        }

        var result = Regex.Replace(builder.ToString(), @"\s+", " ").Trim().TrimEnd('.').Trim();
        if (result.Length > maxLength)
        {
            result = result.Substring(0, maxLength).Trim();
        }

        return result;
    }

    private static bool WriteNfoIfChanged(string path, string content, SyncState state, List<string> changedPaths)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        if (File.Exists(path)
            && state.NfoHashes.TryGetValue(path, out var previousHash)
            && string.Equals(previousHash, hash, StringComparison.Ordinal))
        {
            return false;
        }

        var written = WriteTextIfChanged(path, content);
        if (written)
        {
            changedPaths.Add(path);
        }

        state.NfoHashes[path] = hash;
        return written;
    }

    private static bool WriteTextIfChanged(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return true;
    }

    private static bool WriteBytesIfChanged(string path, byte[] content)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return true;
    }

    private static bool IsInsideLibrary(string libraryPath, string path)
    {
        var fullLibrary = Path.GetFullPath(libraryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullLibrary, StringComparison.Ordinal);
    }

    private static int DeleteFolder(string folder)
    {
        var count = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
        Directory.Delete(folder, recursive: true);
        return count;
    }

    private static SyncState LoadState(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var state = JsonSerializer.Deserialize<SyncState>(File.ReadAllText(path));
                if (state is not null)
                {
                    return state;
                }
            }
        }
        catch (Exception)
        {
            // ignore corrupt state
        }

        return new SyncState();
    }

    private static void SaveState(string path, SyncState state)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
    }
}
