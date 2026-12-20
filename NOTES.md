# Handoff notes (DRTV Jellyfin plugin)

Repo: `/home/kress/source/repos/jellyfin/jellyfin-plugin-drtv`
Status: working, verified end-to-end in a local Jellyfin 10.11.3 container. Not yet deployed to the Pi (`raspberrypi`, 10.11.3) because SSH key auth from the Void host is refused (`Permission denied (publickey)` for root/pi/kress).

## Requirements as stated by the user

- Stream select DRTV series directly from Jellyfin using yt-dlp.
- Must work like a normal series and display like a normal series (not a Channel plugin).
- Plugin settings must let the user look up a series/film by name and have it show up in Jellyfin.

## Architecture

Library items are real Jellyfin items: the plugin (scheduled task) materializes files in a configured library folder, and Jellyfin scans them normally (Series/Season/Episode or Movie). `IMediaSourceProvider` resolves the actual stream at play time with yt-dlp.

- `Plugin.cs` / `PluginConfiguration.cs`: `BasePlugin<PluginConfiguration>` + `IHasWebPages`; config keys `Urls` (list of DRTV item URLs), `LibraryPath`, `YtDlpPath`.
- `DrtvApi.cs`: DRTV metadata client (`production-cdn.dr-massive.com/api/page`) + URL parsing + models (`DrtvSeries`/`DrtvSeason`/`DrtvEpisode`/`DrtvMovie`).
- `DrtvSyncer.cs`: sync logic. For each configured URL:
  - `/serie/...` -> TV layout under `<LibraryPath>/<Show>/`: `tvshow.nfo` (with `<uniqueid type="drtv">` and `<lockdata>true</lockdata>`), `poster.jpg`, `fanart.jpg`, `Season <seasonNumber>/S<season>E<ep:00> - <Title>.strm|.nfo|-thumb.jpg`.
  - `/program/`, `/film/`, `/movie/` -> movie folder `<Title> (<Year>)/` with `<Title> (<Year>).strm|.nfo`, `poster.jpg`, `fanart.jpg`, `-thumb.jpg`.
  - `.strm` contains the public DRTV URL (`https://www.dr.dk/drtv/...`); episode/movie id is also in NFO `uniqueid type="drtv"`.
  - State file `<LibraryPath>/.drtv-state.json` maps DRTV id -> folder name (handles renames); de-selected items are deleted from disk. Stale files (e.g. episodes no longer on DRTV) are pruned. Existing `.strm` episodes are skipped on resync (fast, 0 changes).
  - Changed paths reported via `ILibraryMonitor.ReportFileSystemChanged` + `ILibraryManager.QueueLibraryScan()`.
- `DrtvSyncTask.cs`: `IScheduledTask` "DRTV Sync", key `d4f1a7c2-3b8e-4e6a-9f21-7c5d2b8a1e64`, triggers StartupTrigger + every 6h, category Library.
- `DrtvMediaSourceProvider.cs`: `IMediaSourceProvider`. Matches items whose path ends `.strm` and has `ProviderIds["drtv"]`; reads URL from `.strm`, runs `yt-dlp -J --no-warnings --no-playlist --no-cache-dir <url>` (45s timeout, 10 min in-memory cache, per-episode lock), picks the highest non-SpokenSubtitles/SignLanguage/VisuallyInterpreted video format, uses its `manifest_url` (DRTV HLS master), builds `MediaSourceInfo` with video+audio streams, duration from yt-dlp, and Danish subtitle streams (VTT, external URL, `IsExternal=true`). The source is advertised for **DirectPlay** (`Container="hls"`, `SupportsDirectPlay=true`, `IsRemote=false`, `Bitrate` set, `VideoType=VideoFile`, `Id=item.Id.ToString("N")`): Jellyfin Web plays `Path` (the DRTV master manifest) directly with hls.js and seeks client-side; clients without HLS direct play fall back to server transcode of the same URL.
- `Configuration/configPage.html`: embedded config page. Search UI calls DRTV search API directly from the browser (CORS allows it) and adds URLs to the textarea; Save POSTs `/Plugins/<guid>/Configuration`; Sync now finds task by `Name == "DRTV Sync"` (task `Id` in API is a GUID-hash, NOT the plugin task Key) and polls it. Auth token read from `localStorage.jellyfin_credentials`.
- Plugin GUID: `9a3f6c1e-4f52-4d8a-b9a7-2c5e8d41b6f3`.
- Build: `./build.sh` (Docker `mcr.microsoft.com/dotnet/sdk:9.0`, host has no dotnet and is musl). Output `dist/DRTV_1.0.0.0/{Jellyfin.Plugin.Drtv.dll, meta.json}`. `meta.json` targetAbi 10.11.0.0. `build.sh` cleans `out/` inside the container because root-owned files from prior builds cannot be removed by the host user.

## DRTV APIs (verified)

Metadata page API (no auth):
`GET https://production-cdn.dr-massive.com/api/page?device=web_browser&item_detail_expand=all&lang=da&max_list_prefetch=3&path=<path>`
- `/serie/{slug}_{id}` -> `entries[0].item.show` has title/description/images (poster/wallpaper/tile)/genres (list of strings)/seasons.items.
- `/saeson/{slug}_{id}` -> `item.episodes.items` (path, episodeNumber, contextualTitle, episodeName, title, shortDescription, duration, images.tile).
- `/episode/{slug}_{id}` -> detail (full description, contextualTitle, duration, images, customFields.AvailableFrom ISO date, season.seasonNumber).
- `/program/{slug}_{id}` -> standalone film/programme item (title, description, duration, releaseYear, images, customFields.AvailableFrom).

Search API (no auth; CORS header is `access-control-allow-origin: https://*.deltatre.digital`, NOT `*`, so browser fetches from the Jellyfin origin fail — plugin proxies it via `GET /Drtv/Search?term=<q>` in `DrtvSearchController.cs`):
`GET https://api.drtv-platform.dr.dk/api/v2/search?term=<q>&sessionId=<uuid>&group=0&device=web_browser&lang=da&max_results=20&sub=Anonymous&ff=idp,ldp,rpt&segments=drtv,optedout`
- ALL of `group=0`, `ff`, `segments`, `sub`, `max_results`, `device`, `lang` matter: omitting `ff`/`segments` returns 200 with empty lists; missing `group` gives 400 "group must be int or bool value"; missing sessionId/userId gives 400.
- Response: `series.items` (show items with path `/serie/...`), `playable.items` (types `episode` and `program`; UI filters out `episode`).

Stream resolution: yt-dlp extractor `drtv` works (installed on Void host at `~/.local/bin/yt-dlp`, version 2026.12.12). Episode URL must include `/drtv/` (`https://www.dr.dk/drtv/episode/...`); API `path` is `/episode/...` without `/drtv`.

## Jellyfin 10.11 gotchas discovered (important)

1. **`MediaSourceInfo.Id`**: must be a parseable GUID (`DynamicHlsHelper` does `Guid.Parse(MediaSourceId)` on transcode paths). It is set to `item.Id.ToString("N")` (same as the item/static source) because Jellyfin Web's `getOptimalMediaSource` always prefers the media source whose `Id === item.Id` and picks it whenever `SupportsTranscoding` is true, bypassing a dynamic source with a different id and then sending the `.strm` page URL to ffmpeg (transcode fails).
2. **Library type "Mixed movies and shows"** (`collectionType=mixed`) has no `CollectionType.mixed` enum member; collection folder resolves with `CollectionType = null` and Jellyfin's null-collection resolvers handle both series and movies. Do NOT convert an existing `tvshows` library to mixed in place: the cached collection folder keeps resolving old folders as Series (movie folder became Series+Episode until a fresh mixed library was created in a clean config dir).
3. **Dynamic source ordering**: `MediaSourceManager.GetPlaybackMediaSources` returns static `.strm` source(s) + dynamic providers, then `SortMediaSources` orders VideoType==VideoFile first and width descending, and drops Placeholder. Setting `VideoType = VideoFile` + width/height on the dynamic source makes it first (`MediaSources[0]`), before the unplayable static `.strm` source.
4. **Static `.strm` source causes a failing remote probe**: every `GetPlaybackMediaSources` for a `.strm` item triggers `RefreshMetadata` with `EnableRemoteContentProbe`; ffprobe on the dr.dk HTML URL fails and logs `Probe Provider ... ffprobe failed - streams and format are both null` (seen per PlaybackInfo, adds ~1s). Playback still works; logs are noisy. Cause: `MediaSourceManager.GetPlaybackMediaSources` checks `item.Path.EndsWith(".strm")` unconditionally.
5. **Item `RunTimeTicks` stays null** for our items: Jellyfin's metadata merge ignores provider runtime for Audio/Video (`MetadataService.MergeData` only copies runtime for non-Video), and probe fails on the .strm page. Runtime IS present on the resolved `MediaSources[0].RunTimeTicks` from yt-dlp (e.g. 70200000000 for a 117min episode). Not fixed; cosmetic.
6. **NFO reading works** (title, plot, aired, year, genre, provider id, lockdata) but runtime from NFO is ignored for video items (see 5). `ProviderIds["drtv"]` is populated from `<uniqueid type="drtv">`, which the media provider uses for matching. Series metadata needs `tvshow.nfo` (already handled by Jellyfin's null-collection resolver) and Season folders (`Season 2008` etc. work; Jellyfin displays "Sæson 1" localized).
7. Episode filenames `S<season>E<ep:00> - <title>.strm` and `Season <n>/<n> - Title.strm` styles both parse, but explicit `SyyyyEnn` + `Season yyyy` folder was used.
8. Plugin task triggers run the sync on server start (StartupTrigger) immediately after plugin load.
9. Subtitles: `MediaSourceInfo.MediaStreams` entry with `Codec="vtt"`, `Language="da"`, `Path=<vtt url>`, `IsExternal=true`; server sets `DeliveryMethod=External`, `IsExternalUrl=true`, `DeliveryUrl=<vtt url>` for profiles offering vtt/srt external. DRTV VTT CDN returns `Access-Control-Allow-Origin: *`, so the browser can fetch it directly. For transcode/burn-in, `SubtitleEncoder` handles remote external Path via ffmpeg.
10. Direct play: the dynamic source is advertised for DirectPlay (`SupportsDirectPlay=true`, `Container="hls"`, `IsRemote=false`, `Bitrate` set, `Id=item.Id.ToString("N")`); Jellyfin Web prefers the source with `Id === item.Id`, so the id must match the item id. Clients that cannot direct play HLS get `TranscodingUrl` (`ContainerNotSupported`) and Jellyfin remuxes (`-codec:v copy`) the DRTV master manifest -> own HLS.
11. Plugin config page `<script>` must live INSIDE the `div[data-role="page"]` element. Jellyfin Web's `viewContainer.normalizeNewView` only sets `hasScript` when `elem.querySelector('script') != null`; a trailing script after the closing page div is dropped/never executed, so no event handlers attach and `load()` never runs (page looked empty and Search did nothing). Also disable browser cache when retesting config page HTML since the embedded resource file is cached aggressively.

## Seeking: why playback is DirectPlay (not server transcode)

DRTV serves each variant as one fMP4 file addressed with `EXT-X-BYTERANGE` segments. ffmpeg's HLS demuxer cannot seek fMP4 HLS (ffmpeg trac #7359 / mpv #15184; ffmpeg 6.1, 7.1 and current master all fail: `Invalid NAL unit size` / zero-byte output; tested seek to 10/30/80 min directly in the Jellyfin container). Jellyfin's HLS controller restarts ffmpeg with `-ss` on every client seek, so the server-transcode path streams from the start but stalls on any seek/forward/rewind. Rewriting playlists (proxy/range playlists, self-contained segments, single whole-file segment) does not fix it: single-segment HLS makes ffmpeg snap video seeks back to segment start (0), and multi-segment fMP4 still hits the demuxer bug.

The fix is to hand the client the DRTV master manifest as a **DirectPlay** source:
- `MediaSourceInfo.Container = "hls"` (matches desktop Jellyfin Web's `DirectPlayProfiles` entry `{Container: "hls", ...}` and makes web's `isHls()` true),
- `SupportsDirectPlay = true`, `SupportsDirectStream = false`, `SupportsTranscoding = true` (fallback for clients that cannot direct play HLS),
- `IsRemote = false` (Jellyfin Web refuses direct play of remote media on TV/Tizen/webOS clients unless `AppFeature.RemoteVideo`; also avoids remote-source bitrate bypass so set `Bitrate` explicitly),
- `Bitrate` set to video+audio kbps so `IsBitrateLimitExceeded` does not force a transcode for users with normal bitrate caps,
- `Id = item.Id.ToString("N")` so web picks it as the item's own media source.

Jellyfin Web on desktop then loads `MediaSource.Path` (DRTV master manifest) with hls.js; hls.js handles byte-range fMP4 segments and seeking natively (forward/backward seek verified). Native-HLS TV clients (Tizen) direct play the same manifest. Clients without HLS direct play get the server transcode fallback (plays from start; seeking still limited by the ffmpeg bug).

## Verification done (local test)

Test env: `/home/kress/.hermes/cache/scratch/drtv-test` (container `jf-drtv-test2`, port 18097, configs `config2/`, media `media2/`, yt-dlp standalone binary in `tools/yt-dlp`; old `jf-drtv-test` on 18096 is the earlier stale-library experiment). Token files `token2.txt`/`userid2.txt`; admin/testpass123. API setup: POST `/Startup/Configuration`, GET `/Startup/User` (creates user), POST `/Startup/User`, POST `/Startup/Complete`, POST `/Users/AuthenticateByName`.

Verified:
- Plugin loads; config updates via `/Plugins/<guid>/Configuration`; `/web/ConfigurationPages` lists `drtv`; `/web/ConfigurationPage?name=drtv` returns the page.
- Sync of `badehoteller_404047` + programme `svinkloev-badehotel-_-genopbygningen_214784`: 21 files in ~6s; resync 0 changes; full series Frank & Kastaniegaarden (162 files up to season 10 when cancelled; ~4 min for many seasons due to per-episode detail fetch).
- Library scan in fresh mixed library produced: Series `Badehoteller` (overview, year, poster/backdrop, provider id drtv), Season `Sæson 1`, 4 Episodes (titles Hornbækhus/Kandestederne/Svinkløv/Melsted, overviews, years, thumbs), Movie `Svinkløv Badehotel - genopbygningen` (year 2019, overview, poster+thumb+backdrop, provider id drtv).
- PlaybackInfo with web-like DeviceProfile: `MediaSources[0]` is the DRTV source (`Id` = item id N-format, `Container=hls`, `SupportsDirectPlay=true`, `Path`=akamai master_manifest.m3u8; RunTimeTicks 70200000000; video+audio+vtt streams). In headless Chromium with a real click on Play (`cdp_play_test.mjs`, 7/7 pass): playback starts, duration 7020.44s, subtitle track "Dansk", hls.js fetches manifest/variants/segments directly from akamaized.net (0 Jellyfin transcode playlists), seek to 30:00 and back to 10:00 works (byte-range requests from the mp4).
- Fallback transcode (profile without HLS direct play): `/Videos/{id}/master.m3u8` 200, first segment 211,876 bytes valid TS in ~2.2s (plays from start; seek limited by ffmpeg fMP4 bug).
- Config page in headless Chromium (`cdp_search_test.mjs`): load() populates fields (`/media/drtv`, `/tools/yt-dlp`, saved URLs); search "badehotel" calls `/Drtv/Search?term=badehotel` and renders Series `Badehoteller` plus Films `Svinkløv Badehotel - genopbygningen` (Added) and `Sonja Oppenhagen - Linedansen gennem livet` (Add).

Known remaining:
- Item runtime null until playback (see gotcha 5).
- Subtitle track present in player; VTT fetched by hls.js/native subtitle rendering (textTracks length 1 verified).
- No unit tests yet.
- Everything committed on main (4 initial commits + settings/search fixes).

## Next steps

1. Deploy to Pi: copy `dist/DRTV_1.0.0.0/` to `/var/lib/jellyfin/plugins/` (needs sudo), install yt-dlp standalone arm64 binary accessible to jellyfin service user, restart jellyfin.
2. Pick/create library folder on Pi and add it in Jellyfin as **Mixed movies and shows** (must be mixed from the start; if reusing an existing tvshows library it will misclassify movies until library/DB is fresh).
3. Dashboard -> Plugins -> DRTV: set LibraryPath (e.g. under `/mnt/drive` or wherever media lives — exfat USB writable by jellyfin), YtDlpPath (e.g. `/usr/local/bin/yt-dlp`), search/add series & films, Save, Sync now.
4. Optional improvements: reduce ffprobe noise/latency from static .strm probe; populate item runtime (e.g. by writing a probeable `.strm`? or via provider metadata workaround); add tests; commit repo if asked.

## Useful commands

```
# rebuild plugin
cd /home/kress/source/repos/jellyfin/jellyfin-plugin-drtv && ./build.sh
# test containers (can be restarted; scratch dir holds state)
docker ps -a | grep jf-drtv
docker logs jf-drtv-test2 --tail 50
# teardown test containers
docker rm -f jf-drtv-test jf-drtv-test2
```
