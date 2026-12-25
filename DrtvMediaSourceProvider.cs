using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Drtv;

public class DrtvMediaSourceProvider : IMediaSourceProvider
{
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ResolveLocks = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Regex AttributeRegex = new("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)", RegexOptions.Compiled);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private static readonly string[] DisallowedAccessServices = { "AudioDescription", "SpokenSubtitles", "SignLanguage", "VisuallyInterpreted" };

    private readonly ILogger<DrtvMediaSourceProvider> _logger;

    public DrtvMediaSourceProvider(ILogger<DrtvMediaSourceProvider> logger)
    {
        _logger = logger;
    }

    private sealed record CacheEntry(MediaSourceInfo Source, DateTime Expires);

    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        if (item is null
            || string.IsNullOrEmpty(item.Path)
            || !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var episodeId = GetDrtvId(item);
        if (string.IsNullOrEmpty(episodeId))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        var url = ReadStrmUrl(item.Path);
        if (string.IsNullOrEmpty(url) || !url.Contains("dr.dk/drtv/", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<MediaSourceInfo>();
        }

        try
        {
            var source = await ResolveAsync(item.Id.ToString("N"), url, cancellationToken).ConfigureAwait(false);
            return source is null ? Array.Empty<MediaSourceInfo>() : new[] { source };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DRTV: failed to resolve stream for {Url}", url);
            return Array.Empty<MediaSourceInfo>();
        }
    }

    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    private async Task<MediaSourceInfo?> ResolveAsync(string sourceId, string url, CancellationToken cancellationToken)
    {
        if (Cache.TryGetValue(url, out var cached) && cached.Expires > DateTime.UtcNow)
        {
            return cached.Source;
        }

        var gate = ResolveLocks.GetOrAdd(url, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Cache.TryGetValue(url, out cached) && cached.Expires > DateTime.UtcNow)
            {
                return cached.Source;
            }

            using var document = await ExtractAsync(url, cancellationToken).ConfigureAwait(false);
            if (document is null)
            {
                return null;
            }

            var source = await BuildMediaSourceAsync(sourceId, document, cancellationToken).ConfigureAwait(false);
            if (source is not null)
            {
                Cache[url] = new CacheEntry(source, DateTime.UtcNow.Add(CacheDuration));
            }

            return source;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<JsonDocument?> ExtractAsync(string url, CancellationToken cancellationToken)
    {
        var executable = FindYtDlp();
        if (executable is null)
        {
            _logger.LogError("DRTV: yt-dlp not found (configured path: {Path})", Plugin.Instance.Configuration.YtDlpPath);
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-J");
        startInfo.ArgumentList.Add("--no-warnings");
        startInfo.ArgumentList.Add("--no-playlist");
        startInfo.ArgumentList.Add("--no-cache-dir");
        startInfo.ArgumentList.Add(url);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // process already exited
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogWarning("DRTV: yt-dlp timed out for {Url}", url);
            return null;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            _logger.LogWarning("DRTV: yt-dlp failed ({Code}) for {Url}: {Error}", process.ExitCode, url, Truncate(stderr, 300));
            return null;
        }

        try
        {
            return JsonDocument.Parse(stdout);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "DRTV: could not parse yt-dlp output for {Url}", url);
            return null;
        }
    }

    private async Task<MediaSourceInfo?> BuildMediaSourceAsync(string sourceId, JsonDocument document, CancellationToken cancellationToken)
    {
        var root = document.RootElement;
        if (!root.TryGetProperty("formats", out var formatsElement) || formatsElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        JsonElement? best = null;
        double bestScore = double.MinValue;
        foreach (var format in formatsElement.EnumerateArray())
        {
            var vcodec = GetString(format, "vcodec");
            if (string.IsNullOrEmpty(vcodec) || string.Equals(vcodec, "none", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var formatId = GetString(format, "format_id") ?? string.Empty;
            var formatManifestUrl = GetString(format, "manifest_url") ?? GetString(format, "url") ?? string.Empty;
            if (IsDisallowedAccessService(formatId) || IsDisallowedAccessService(formatManifestUrl))
            {
                continue;
            }

            var score = (GetDouble(format, "height") ?? 0) * 1_000_000 + (GetDouble(format, "tbr") ?? 0);
            if (best is null || score > bestScore)
            {
                best = format;
                bestScore = score;
            }
        }

        if (best is null)
        {
            return null;
        }

        var chosen = best.Value;
        var masterUrl = GetString(chosen, "manifest_url") ?? GetString(chosen, "url");
        if (string.IsNullOrEmpty(masterUrl))
        {
            return null;
        }

        var variantUrl = GetString(chosen, "url");
        var manifest = await FetchManifestAsync(masterUrl, cancellationToken).ConfigureAwait(false);
        var layout = ParseManifest(manifest, masterUrl);

        var audioStreams = new List<MediaStream>();
        var variantIndex = 0;
        if (layout is not null)
        {
            variantIndex = layout.Variants.FindIndex(variant =>
                !string.IsNullOrEmpty(variantUrl)
                && string.Equals(variant.Url, variantUrl, StringComparison.OrdinalIgnoreCase));
        }

        var defaultAudioIndex = 0;
        if (layout is null || variantIndex < 0)
        {
            audioStreams.Add(new MediaStream
            {
                Index = 0,
                Type = MediaStreamType.Audio,
                Codec = "aac",
                Channels = 2,
                SampleRate = 48000,
                IsDefault = true
            });
            variantIndex = 0;
        }
        else
        {
            // Jellyfin treats every audio stream except the first as "secondary audio", so only the
            // first ffmpeg audio rendition is exposed as an audio track. Later renditions stay as
            // padding entries so Jellyfin's ffmpeg stream index still matches the manifest.
            for (var i = 0; i < layout.Audios.Count; i++)
            {
                audioStreams.Add(new MediaStream
                {
                    Index = i,
                    Type = i == 0 ? MediaStreamType.Audio : MediaStreamType.Data,
                    Codec = "aac",
                    Channels = layout.Audios[i].Channels,
                    SampleRate = 48000,
                    IsDefault = i == 0
                });
            }
        }

        var videoBitrate = GetDouble(chosen, "tbr");
        var streams = new List<MediaStream>(audioStreams);
        var nextIndex = audioStreams.Count;
        if (layout is null || variantIndex < 0)
        {
            streams.Add(new MediaStream
            {
                Index = nextIndex++,
                Type = MediaStreamType.Video,
                Codec = NormalizeCodec(GetString(chosen, "vcodec")),
                Width = (int?)GetDouble(chosen, "width"),
                Height = (int?)GetDouble(chosen, "height"),
                BitRate = videoBitrate is { } tbr ? (int)Math.Round(tbr * 1000) : null,
                AverageFrameRate = (float?)GetDouble(chosen, "fps"),
                RealFrameRate = (float?)GetDouble(chosen, "fps"),
                IsDefault = true
            });
        }
        else
        {
            // Jellyfin maps ffmpeg streams by position in this list (EncodingHelper.FindIndex),
            // so every DRTV variant ffmpeg sees must be present in manifest order.
            var chosenStream = new MediaStream
            {
                Index = audioStreams.Count,
                Type = MediaStreamType.Video,
                Codec = NormalizeCodec(GetString(chosen, "vcodec")),
                Width = (int?)GetDouble(chosen, "width"),
                Height = (int?)GetDouble(chosen, "height"),
                BitRate = videoBitrate is { } tbr ? (int)Math.Round(tbr * 1000) : null,
                AverageFrameRate = (float?)GetDouble(chosen, "fps"),
                RealFrameRate = (float?)GetDouble(chosen, "fps"),
                IsDefault = true
            };
            nextIndex = audioStreams.Count + 1;
            for (var i = 0; i < layout.Variants.Count; i++)
            {
                if (i == variantIndex)
                {
                    streams.Add(chosenStream);
                    continue;
                }

                var variant = layout.Variants[i];
                streams.Add(new MediaStream
                {
                    Index = nextIndex++,
                    Type = MediaStreamType.Video,
                    Codec = variant.Codec,
                    Width = variant.Width,
                    Height = variant.Height,
                    BitRate = variant.BitRate,
                    IsDefault = false
                });
            }
        }

        if (root.TryGetProperty("subtitles", out var subtitles) && subtitles.ValueKind == JsonValueKind.Object)
        {
            var index = nextIndex;
            foreach (var subtitle in subtitles.EnumerateObject())
            {
                var language = subtitle.Name;
                if (!language.StartsWith("da", StringComparison.OrdinalIgnoreCase)
                    || IsDisallowedAccessService(language)
                    || subtitle.Value.ValueKind != JsonValueKind.Array
                    || subtitle.Value.GetArrayLength() == 0)
                {
                    continue;
                }

                var subtitleUrl = GetString(subtitle.Value[0], "url");
                if (string.IsNullOrEmpty(subtitleUrl))
                {
                    continue;
                }

                streams.Add(new MediaStream
                {
                    Index = index++,
                    Type = MediaStreamType.Subtitle,
                    Codec = "vtt",
                    Language = "da",
                    Path = "/Drtv/Subtitle?url=" + Uri.EscapeDataString(subtitleUrl),
                    IsExternal = true,
                    Title = SubtitleTitle(language)
                });
            }
        }

        var nextRemappedIndex = 1;
        MediaStream? primarySubtitle = null;
        foreach (var stream in streams)
        {
            if (stream.Type == MediaStreamType.Subtitle)
            {
                if (primarySubtitle is null)
                {
                    primarySubtitle = stream;
                    stream.Index = 0;
                }
            }
            else
            {
                stream.Index = nextRemappedIndex++;
            }
        }

        if (primarySubtitle is not null)
        {
            foreach (var stream in streams)
            {
                if (stream.Type == MediaStreamType.Subtitle && !ReferenceEquals(stream, primarySubtitle))
                {
                    stream.Index = nextRemappedIndex++;
                }
            }
        }

        defaultAudioIndex = streams.FirstOrDefault(stream => stream.Type == MediaStreamType.Audio && stream.IsDefault)?.Index ?? 0;

        var duration = GetDouble(root, "duration");
        var bitrate = videoBitrate is { } kbps ? (int)Math.Round((kbps + 192) * 1000) : (int?)null;
        return new MediaSourceInfo
        {
            Id = sourceId,
            Name = "DRTV",
            Path = masterUrl,
            Protocol = MediaProtocol.Http,
            Container = "hls",
            Type = MediaSourceType.Default,
            IsRemote = false,
            Bitrate = bitrate,
            SupportsDirectPlay = true,
            SupportsDirectStream = false,
            SupportsTranscoding = true,
            SupportsProbing = false,
            VideoType = VideoType.VideoFile,
            RunTimeTicks = duration is > 0 ? (long)(duration.Value * TimeSpan.TicksPerSecond) : null,
            MediaStreams = streams,
            DefaultAudioStreamIndex = defaultAudioIndex
        };
    }

    private static async Task<string?> FetchManifestAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record AudioRendition(string GroupId, int Channels);

    private sealed record VideoVariant(string Url, string? AudioGroup, string Codec, int? Width, int? Height, int? BitRate);

    private sealed record ManifestLayout(List<AudioRendition> Audios, List<VideoVariant> Variants);

    private static ManifestLayout? ParseManifest(string? manifest, string masterUrl)
    {
        if (string.IsNullOrEmpty(manifest))
        {
            return null;
        }

        var audios = new List<AudioRendition>();
        var variants = new List<VideoVariant>();
        Dictionary<string, string>? pendingVariant = null;
        foreach (var rawLine in manifest.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var attributes = ParseAttributes(line.Substring("#EXT-X-MEDIA:".Length));
                if (attributes.TryGetValue("TYPE", out var type)
                    && string.Equals(type, "AUDIO", StringComparison.OrdinalIgnoreCase))
                {
                    var groupId = attributes.GetValueOrDefault("GROUP-ID") ?? string.Empty;
                    var channels = attributes.TryGetValue("CHANNELS", out var channelText)
                        && int.TryParse(channelText, out var parsedChannels) ? parsedChannels : 2;
                    audios.Add(new AudioRendition(groupId, channels));
                }

                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pendingVariant = ParseAttributes(line.Substring("#EXT-X-STREAM-INF:".Length));
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (pendingVariant is not null)
            {
                var variantUrl = ResolveUrl(masterUrl, line);
                pendingVariant.TryGetValue("AUDIO", out var audioGroup);
                int? width = null;
                int? height = null;
                if (pendingVariant.TryGetValue("RESOLUTION", out var resolution))
                {
                    var parts = resolution.Split('x');
                    if (parts.Length == 2
                        && int.TryParse(parts[0], out var parsedWidth)
                        && int.TryParse(parts[1], out var parsedHeight))
                    {
                        width = parsedWidth;
                        height = parsedHeight;
                    }
                }

                int? bandwidth = pendingVariant.TryGetValue("BANDWIDTH", out var bandwidthText)
                    && int.TryParse(bandwidthText, out var parsedBandwidth) ? parsedBandwidth : null;
                var codec = "h264";
                if (pendingVariant.TryGetValue("CODECS", out var codecs))
                {
                    var videoCodec = codecs.Split(',').FirstOrDefault()?.Trim();
                    if (!string.IsNullOrEmpty(videoCodec))
                    {
                        codec = NormalizeCodec(videoCodec);
                    }
                }

                variants.Add(new VideoVariant(variantUrl, audioGroup, codec, width, height, bandwidth));
                pendingVariant = null;
            }
        }

        return variants.Count == 0 ? null : new ManifestLayout(audios, variants);
    }

    private static Dictionary<string, string> ParseAttributes(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex.Matches(text))
        {
            var value = match.Groups[2].Value.Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value.Substring(1, value.Length - 2);
            }

            attributes[match.Groups[1].Value] = value;
        }

        return attributes;
    }

    private static string ResolveUrl(string baseUrl, string relative)
    {
        return Uri.TryCreate(new Uri(baseUrl), relative, out var resolved) ? resolved.AbsoluteUri : relative;
    }

    private static string? GetDrtvId(BaseItem item)
    {
        foreach (var pair in item.ProviderIds)
        {
            if (string.Equals(pair.Key, "drtv", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? ReadStrmUrl(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                {
                    return trimmed;
                }
            }
        }
        catch (Exception)
        {
            // unreadable strm
        }

        return null;
    }

    private static string? FindYtDlp()
    {
        var configured = Plugin.Instance.Configuration.YtDlpPath?.Trim();
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(configured))
        {
            candidates.Add(configured);
            if (!Path.IsPathRooted(configured))
            {
                foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
                {
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        candidates.Add(Path.Combine(dir, configured));
                    }
                }
            }
        }

        candidates.AddRange(new[]
        {
            "/usr/local/bin/yt-dlp",
            "/usr/bin/yt-dlp",
            "/config/tools/yt-dlp",
            "/usr/local/bin/yt-dlp_linux",
            "/usr/bin/yt-dlp_linux"
        });

        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool IsDisallowedAccessService(string value)
    {
        return DisallowedAccessServices.Any(service => value.Contains(service, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeCodec(string? vcodec)
    {
        if (string.IsNullOrEmpty(vcodec))
        {
            return "h264";
        }

        if (vcodec.StartsWith("avc", StringComparison.OrdinalIgnoreCase))
        {
            return "h264";
        }

        if (vcodec.StartsWith("hev", StringComparison.OrdinalIgnoreCase) || vcodec.StartsWith("hvc", StringComparison.OrdinalIgnoreCase))
        {
            return "hevc";
        }

        if (vcodec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase) || vcodec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase))
        {
            return "vp9";
        }

        if (vcodec.StartsWith("av01", StringComparison.OrdinalIgnoreCase))
        {
            return "av1";
        }

        return vcodec;
    }

    private static string SubtitleTitle(string language)
    {
        return language.ToLowerInvariant() switch
        {
            "da" => "Dansk",
            "da_foreign" => "Dansk (fremmedsprog)",
            "da_combined" => "Dansk (kombineret)",
            _ => language
        };
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static double? GetDouble(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        value = value.Trim();
        return value.Length <= maxLength ? value : value.Substring(0, maxLength);
    }
}
