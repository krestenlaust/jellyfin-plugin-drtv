# DRTV for Jellyfin

Jellyfin 10.11 plugin that brings selected DRTV series and films/programmes into your library as regular Jellyfin items.

- Series are written as normal TV library layout (`Show/tvshow.nfo`, `poster.jpg`, `fanart.jpg`, `Season N/S<N>E<M> - Title.strm/.nfo/-thumb.jpg`).
- Films/programmes are written as movie folders (`Title (Year)/Title (Year).strm/.nfo`, `poster.jpg`, `fanart.jpg`, `-thumb.jpg`).
- Playback is resolved on demand by `IMediaSourceProvider`: it runs `yt-dlp -J` on the DRTV episode URL and returns the HLS master manifest plus Danish subtitle tracks to Jellyfin. Nothing is downloaded ahead of time.
- Plugin settings page searches DRTV (series and films/programmes) and lets you add results with one click.

## Build

```
./build.sh
```

Output: `dist/DRTV_1.0.0.0/` (plugin DLL + `meta.json`). Build uses Docker image `mcr.microsoft.com/dotnet/sdk:9.0` because the host is musl and has no local .NET SDK.

## Install

1. Copy `dist/DRTV_1.0.0.0/` to `/var/lib/jellyfin/plugins/DRTV_1.0.0.0/` and restart Jellyfin.
2. Make sure `yt-dlp` is installed and executable by the Jellyfin service user (standalone Linux binary works: `yt-dlp_linux_aarch64` on the Raspberry Pi, `chmod +x`, e.g. `/usr/local/bin/yt-dlp`).
3. Create the library folder on disk. The sync task automatically creates a **DRTV** library (Mixed movies and shows) for it if the folder is not in one yet.
4. Open Dashboard -> Plugins -> DRTV, set the library folder and yt-dlp path, search for and add series/films, Save, then Sync now (or wait for the 6-hourly task / server restart).

## API for automation

The plugin exposes authenticated JSON endpoints on the Jellyfin server. Create an API key in Dashboard -> API Keys and send it as `X-Emby-Token` (`Authorization: Bearer` is not accepted by Jellyfin):

- `GET /Drtv/Search?term=<query>` — DRTV search results (`series.items`, `playable.items`; item URLs are `https://www.dr.dk/drtv` + `item.path`)
- `POST /Drtv/Add` with `{"url": "https://www.dr.dk/drtv/serie/..."}` — add a series or programme, save config and trigger a sync
- `POST /Drtv/Remove` with `{"url": "..."}` — remove it and trigger a sync
- `GET /Drtv/Items` — configured URLs, library path and yt-dlp path
- `POST /Drtv/Sync` — trigger a sync now

```
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" http://127.0.0.1:8096/Drtv/Items
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" -H "Content-Type: application/json" \
  -d '{"url":"https://www.dr.dk/drtv/serie/frank-and-kastaniegaarden_6954"}' \
  http://127.0.0.1:8096/Drtv/Add
```

## Updates from GitHub

Every push to `main` runs `.github/workflows/release.yml`: it builds the plugin, creates a GitHub release (`v1.0.<run>.0`) with the plugin zip, and publishes the Jellyfin repository manifest to GitHub Pages.

Repository manifest URL: `https://kresten.xyz/jellyfin-plugin-drtv/manifest.json`

Add that URL once in Dashboard -> Plugins -> Repositories. Jellyfin's "Check for plugin updates" task then installs new builds automatically (`autoUpdate` is true in `meta.json`).

## Notes

See `NOTES.md` for architecture, DRTV API details, Jellyfin 10.11 gotchas, and verification results.
