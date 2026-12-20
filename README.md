# DRTV for Jellyfin

Jellyfin 10.11 plugin for DRTV series and films.

## Build

```
./build.sh
```

## Install

```
sudo install -d -o jellyfin -g jellyfin /var/lib/jellyfin/plugins/DRTV_1.0.0.0
sudo install -o jellyfin -g jellyfin -m 644 dist/DRTV_1.0.0.0/* /var/lib/jellyfin/plugins/DRTV_1.0.0.0/
sudo systemctl restart jellyfin
```

Install yt-dlp (arm64 example, change the URL for your arch):

```
curl -sSL -o /tmp/yt-dlp https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux_aarch64
sudo install -m 755 /tmp/yt-dlp /usr/local/bin/yt-dlp
```

## Configure

1. Open Dashboard -> Plugins -> DRTV.
2. Set Library folder and yt-dlp path.
3. Search DRTV, add series or films, click Save.
4. Click Sync now.

The sync task creates the DRTV library (Mixed movies and shows) if the folder is not in a library.

## Automate

Create an API key in Dashboard -> API Keys and send it as `X-Emby-Token`.

```
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" http://127.0.0.1:8096/Drtv/Items
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" "http://127.0.0.1:8096/Drtv/Search?term=badehotel"
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" -H "Content-Type: application/json" -d '{"url":"https://www.dr.dk/drtv/serie/frank-and-kastaniegaarden_6954"}' http://127.0.0.1:8096/Drtv/Add
curl -H "X-Emby-Token: $JELLYFIN_API_KEY" -H "Content-Type: application/json" -d '{"url":"https://www.dr.dk/drtv/serie/frank-and-kastaniegaarden_6954"}' http://127.0.0.1:8096/Drtv/Remove
curl -X POST -H "X-Emby-Token: $JELLYFIN_API_KEY" http://127.0.0.1:8096/Drtv/Sync
```

Item URLs are `https://www.dr.dk/drtv` + `item.path` from the search response.

## Update

1. Add this repository URL in Dashboard -> Plugins -> Repositories:

```
https://kresten.xyz/jellyfin-plugin-drtv/manifest.json
```

2. Push to main to build, create a release and update the manifest:

```
git push origin main
```

Jellyfin's plugin update task installs the new version automatically.
