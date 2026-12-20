#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")"

VERSION="1.0.0.0"
OUT="dist/DRTV_${VERSION}"

rm -rf "$OUT"
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:9.0 \
    bash -c 'rm -rf out && dotnet publish -c Release -o /src/out'

mkdir -p "$OUT"
cp out/Jellyfin.Plugin.Drtv.dll meta.json "$OUT/"

echo "Built $OUT"
ls -la "$OUT"
