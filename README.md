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
3. Create the library folder on disk and add it in Jellyfin as **Mixed movies and shows** (`collectionType=mixed`). Create it as mixed from the start; converting an existing TV Shows library in place leaves the old collection type cached until the item is recreated.
4. Open Dashboard -> Plugins -> DRTV, set the library folder and yt-dlp path, search for and add series/films, Save, then Sync now (or wait for the 6-hourly task / server restart).

## Notes

See `NOTES.md` for architecture, DRTV API details, Jellyfin 10.11 gotchas, and verification results.
