#!/usr/bin/env bash
# Installs the FFmpeg shared libraries MusicSpin loads at runtime (FFmpeg 9.1 LGPL; same sonames as FFmpeg.AutoGen 9.0.x).
#   Linux: LGPL shared build from https://github.com/BtbN/FFmpeg-Builds -> ~/.local/share/MusicSpin/ffmpeg
#   macOS: Homebrew `ffmpeg` (found automatically under /opt/homebrew/opt/ffmpeg/lib). Homebrew's build is GPL:
#          fine for local development, but ship your own LGPL build with releases.
# Usage: eng/get-ffmpeg.sh [destination-dir]
set -euo pipefail

FFMPEG_SERIES="9.1"

case "$(uname -s)" in
  Darwin)
    if ! command -v brew >/dev/null 2>&1; then
      echo "Homebrew is required on macOS: https://brew.sh" >&2
      exit 1
    fi
    brew install ffmpeg
    echo "FFmpeg installed via Homebrew at $(brew --prefix ffmpeg)/lib (MusicSpin finds it automatically)."
    exit 0
    ;;
  Linux) ;;
  *)
    echo "Unsupported OS. On Windows use eng/get-ffmpeg.ps1." >&2
    exit 1
    ;;
esac

case "$(uname -m)" in
  x86_64) arch="linux64" ;;
  aarch64 | arm64) arch="linuxarm64" ;;
  *) echo "Unsupported architecture: $(uname -m)" >&2; exit 1 ;;
esac

resolve_ffmpeg_url() { # arch series
  python3 - "$1" "$2" <<'PY'
import json, os, re, sys, urllib.request
arch, series = sys.argv[1], sys.argv[2]
pattern = re.compile(rf"^ffmpeg-n{re.escape(series)}-.*-{re.escape(arch)}-lgpl-shared-{re.escape(series)}\.tar\.xz$")
headers = {"User-Agent": "MusicSpin", "Accept": "application/vnd.github+json"}
token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN")
if token:
    headers["Authorization"] = f"Bearer {token}"
req = urllib.request.Request("https://api.github.com/repos/BtbN/FFmpeg-Builds/releases?per_page=10", headers=headers)
with urllib.request.urlopen(req, timeout=30) as resp:
    releases = json.load(resp)
for rel in releases:
    for asset in rel.get("assets", []):
        if pattern.match(asset.get("name", "")):
            print(asset["browser_download_url"])
            sys.exit(0)
sys.stderr.write(f"No FFmpeg {series} ({arch}, lgpl-shared) asset found in recent BtbN/FFmpeg-Builds releases.\n")
sys.exit(1)
PY
}

dest="${1:-${XDG_DATA_HOME:-$HOME/.local/share}/MusicSpin/ffmpeg}"
name="ffmpeg-n${FFMPEG_SERIES}-latest-${arch}-lgpl-shared-${FFMPEG_SERIES}"
url="https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/${name}.tar.xz"

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

echo "Downloading ${url}"
if ! curl -fsSL "$url" -o "$tmp/ffmpeg.tar.xz"; then
  url="$(resolve_ffmpeg_url "$arch" "$FFMPEG_SERIES")"
  echo "Floating 'latest' unavailable; downloading ${url}"
  curl -fsSL "$url" -o "$tmp/ffmpeg.tar.xz"
fi

if command -v xz >/dev/null 2>&1; then
  tar -xJf "$tmp/ffmpeg.tar.xz" -C "$tmp"
else
  python3 -c "import tarfile,sys; kw={'filter':'tar'} if hasattr(tarfile,'data_filter') else {}; tarfile.open(sys.argv[1],'r:xz').extractall(sys.argv[2],**kw)" "$tmp/ffmpeg.tar.xz" "$tmp"
fi

extracted="$(find "$tmp" -mindepth 1 -maxdepth 1 -type d | head -1)"
[[ -n "$extracted" ]] || { echo "No extracted FFmpeg directory found" >&2; exit 1; }
rm -rf "$dest"
mkdir -p "$(dirname "$dest")"
mv "$extracted" "$dest"
echo "FFmpeg ${FFMPEG_SERIES} (LGPL, shared) installed to $dest"
echo "MusicSpin finds it automatically; for a custom location set MUSICSPIN_FFMPEG_PATH=$dest/lib"
