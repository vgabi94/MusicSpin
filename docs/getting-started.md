# Getting started

## Download

Prebuilt releases are on the [Releases page](https://github.com/vgabi94/MusicSpin/releases) (along with `SHA256SUMS.txt` for verifying downloads). Download `musicspin-<version>-<rid>.tar.gz` and unpack it into a folder. `<rid>` is one of `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64`. Windows and Linux packages include FFmpeg 9.1 in `ffmpeg/`. macOS packages do not: install FFmpeg 9 yourself (see [FFmpeg](#ffmpeg)). On macOS the app is `MusicSpin.app`.

You can also build a portable folder: `./eng/publish.sh` (Linux and macOS) or `./eng/publish.ps1` (Windows). See [Building](building.md).

**Planned:** Windows signing, macOS signing and notarization.

## Portable layout

MusicSpin is portable. Unpack it anywhere (`~/Apps`, `D:\Tools`, a USB stick). It writes nothing to the registry, `%APPDATA%`, `~/.config` or `~/Library`.

```
MusicSpin/
├── music-spin(.exe)            CLI, self-contained single file
├── MusicSpin(.exe)             desktop app, self-contained single file (macOS: MusicSpin.app)
├── MusicSpin.png               on Linux: 512 px app icon for a .desktop launcher
├── TagLibSharp.dll             LGPL tag library, kept outside the single file so it can be replaced
├── ffmpeg/                     LGPL FFmpeg 9.1 shared libraries, when the package includes them
├── README.md, docs/            overview and offline markdown docs (CLI, AI agents, MCP, library, playback)
├── LICENSE, LICENSE-EXCEPTION.txt, THIRD-PARTY-NOTICES.md
└── .usrdata/                   the data folder, created on first use (see below)
```

Linux builds need the system ICU library (`libicu`), which every desktop distribution ships.

## Data folder

MusicSpin keeps everything it writes (settings, the library database, the background player's files) in one folder, the **data folder**.

**Default: `.usrdata` next to the executable.** This is the portable design, and most users never change it. Copy or move the MusicSpin folder and its data goes with it. The App and the CLI share the data folder when they sit side by side.

- The executable folder comes from `AppContext.BaseDirectory`, so the current working directory does not matter.
- macOS `.app` bundle: the data folder is `.usrdata` next to the `.app` (in the folder that contains `MusicSpin.app`). MusicSpin never writes inside the bundle.

```
.usrdata/
├── settings.json      user settings (see below)
├── library.db         LiteDB music library
├── library.lock       cross-process reader-writer lock for the library
├── covers/            cached album covers, one folder per album id (see library.md#cover-art)
├── player.sock        background player endpoint (Unix socket, mode 0600; a named pipe on Windows)
├── player.json        running player info: pid, endpoint, version, output (0600)
├── player.lock        held by the running player (one player per data folder)
├── player.log         background player log (rotated to player.log.1 above 1 MiB)
├── app.log            desktop app log: unexpected failures and crashes (rotated to app.log.1 above 1 MiB)
├── queue.json         the player's saved queue, restored paused by the next player (a corrupt one is moved to queue.json.bad)
├── stations.json      recent and saved radio stations (filters only, no paths; a corrupt one is moved to stations.json.bad on the next change)
└── stations.json.lock cross-process lock for changes to stations.json
```

**Override (optional, advanced):** `--data-dir <path>` or the `MUSICSPIN_DATA_DIR` environment variable. Precedence: `--data-dir` > `MUSICSPIN_DATA_DIR` > the default.

- The path **is** the data folder: it is used as is, and no `.usrdata` is appended. `--data-dir /srv/music-data` puts `library.db` at `/srv/music-data/library.db`.
- A relative path is resolved against the current working directory, and environment variables in it (`%APPDATA%` on Windows) are expanded. An empty `MUSICSPIN_DATA_DIR` is ignored.
- `--data-dir` works on every CLI command, before or after the subcommand, and on the desktop app's command line.
- Use cases:
  - MusicSpin is installed in a read-only location, such as `C:\Program Files`, `/Applications`, or a macOS app that runs from Downloads (translocated).
  - A separate test library that leaves your real one alone.
  - Several independent libraries, each with its own settings, queue and background player.
- Every command, and the MCP server, uses whichever data folder it resolves to. To share one library and player, give every invocation the same override, or none.

`music-spin doctor --json` shows the resolved folder in `dataDir.path`, and where it came from in `dataDir.source`: `portable` (the default), `environment` or `override`.

**When the folder is created, and failure modes:**

- The first command that writes creates the folder (`doctor`, `library add`/`scan`, `play`, App start). Read-only commands such as `tracks` and `albums` never create it. Without it they return an empty library.
- If the folder cannot be created or written, commands exit **9 `data_dir_not_writable`**. This happens in Program Files, `/Applications`, read-only media, when a *file* named `.usrdata` exists, or with a translocated macOS app. To fix it, move MusicSpin somewhere writable, or point the data folder elsewhere with `--data-dir` or `MUSICSPIN_DATA_DIR` (see above). On macOS, an app downloaded from the internet runs from a read-only random path until you move it (for example to `~/Applications`) or run `xattr -dr com.apple.quarantine MusicSpin.app`.
- A corrupt `settings.json` is not fatal. MusicSpin prints a warning on stderr and uses the defaults.
- A corrupt `library.db` gives **exit 10 `library_corrupt`**. Move the file away and rescan. Your music files are never modified.

**Outside the data folder:** a single-file .NET app extracts its native libraries (miniaudio, Avalonia's Skia/HarfBuzz) on first start to `~/.net/<app>/<hash>/` (Windows: `%TEMP%\.net\...`). To keep even these files inside the portable folder, set `DOTNET_BUNDLE_EXTRACT_BASE_DIR`, for example to `<folder>/.usrdata/.net`.

### settings.json

Created with defaults by `doctor` (or by the first command that writes):

| Key | Default | Used by |
|---|---|---|
| `schemaVersion` | `1` | settings format version |
| `volume` | `1.0` | initial volume of a newly started background player (unless `--volume` is given). `play --foreground` defaults to `1.0` and does not read `settings.json` |
| `repeat` | `"off"` | repeat mode (`off`, `one`, `all`) of a newly started background player. Written by `music-spin repeat <mode>` and the MCP `repeat` tool. An unknown value means `off` |
| `shuffle` | `false` | shuffle mode of a newly started background player. Written by `music-spin shuffle <mode>` and the MCP `shuffle` tool |
| `playerIdleTimeoutSeconds` | `900` | the background player exits after this long when it is stopped (or the queue has ended) and no client is subscribed. `0` means never. A paused player does not time out |
| `playbackBufferMs` | `2000` | how much audio the background player decodes ahead of the output, in milliseconds. Values outside `100`..`10000` are clamped. Memory is rate × channels × 4 bytes per second (2 s of 192 kHz stereo = 3 MB) |
| `trayIcon` | `true` | show a tray icon (Play/Pause, Next, Previous, Quit) while the background player runs in a desktop session (see [Playback](playback.md#tray-icon)) |
| `gapless` | `true` | play consecutive queue entries with the same sample rate, channels and bit depth without a gap (see [Playback](playback.md#gapless)) |
| `outputDevice` | `null` | the device a player the App starts plays through (Settings › Audio; `null` is the system default). The CLI uses `--device` |
| `exclusiveMode` | `false` | a player the App starts opens its device exclusively (Settings › Audio). The CLI uses `--exclusive` |
| `normalization` | `"off"` | volume levelling of a newly started background player: `off`, `auto`, `track` or `album` (see [Playback](playback.md#volume-levelling-replaygain--r128)). Written by `music-spin normalize` and Settings › Audio › Volume levelling. An unknown value means `off` |
| `normalizationTargetLufs` | `-18` | target loudness for volume levelling, in LUFS (`-30`..`-8`, clamped) |
| `normalizationPreampDb` | `0` | pre-amp added to volume levelling gains, in dB (`-12`..`+12`, clamped) |
| `equalizerEnabled` | `false` | 10-band graphic equalizer on/off for a newly started player (Settings › Equalizer, `music-spin eq`) |
| `equalizerGains` | `null` | ten band gains in dB (`-12`..`+12`, lowest band first; `null` = all 0) |
| `equalizerPreampDb` | `0` | equalizer manual pre-amp in dB (`-12`..`+12`, before automatic headroom) |
| `equalizerPreset` | `"flat"` | active equalizer preset name, or `null` for custom gains |
| `equalizerPresets` | `null` | map of user-saved equalizer presets (name → 10 gains, up to 64) |
| `theme` | `"dark"` | desktop app theme: `"dark"` or `"light"` (Settings › Appearance) |
| `motion` | `"smooth"` | desktop app animation mode: `"smooth"`, `"fast"`, or `"none"` (Settings › Appearance) |
| `turntableDesign` | `"classic"` | active turntable deck design id (Settings › Turntable) |
| `recordSpeedRpm` | `33.333` | how fast the App's records turn, in rpm: `1`..`78` (Settings › Turntable › Speed, with `16⅔`, `33⅓`, `45` and `78` presets), clamped |
| `vinylTransition` | `true` | choosing an album in the App carries its record onto the deck before it plays (Settings › Turntable). `false` plays it at once |
| `shelfTilt` | `58` | 3D Shelf view tilt angle in degrees (`20`..`80`, Settings › Shelf) |
| `shelfDepth` | `40` | 3D Shelf view perspective depth (`0`..`100`, Settings › Shelf) |
| `volumeInDecibels` | `false` | the App's player bar shows the volume in dB on a loudness bar, 0 to −60 dB spread evenly (Settings › Audio). Only the display: `volume` stays linear |
| `watchLibrary` | `false` | the App scans after changes in the library folders while it runs (Settings › Library). The CLI uses `library watch` |

## FFmpeg

MusicSpin decodes audio with FFmpeg's **shared libraries**, loaded at runtime. It needs **FFmpeg 9.x** (the helper scripts install 9.1): `avcodec-63`, `avformat-63`, `avutil-61` and `swresample-7`. FFmpeg 7.x/8.x libraries won't load.

Search order (the first location that contains the libraries wins; each location is also checked for `lib/` and `bin/` subfolders):

1. `MUSICSPIN_FFMPEG_PATH`
2. `ffmpeg/` next to the executable (Windows and Linux release packages include this folder)
3. the per-user folder: `%LOCALAPPDATA%\MusicSpin\ffmpeg` (Windows), `$XDG_DATA_HOME/MusicSpin/ffmpeg` or `~/.local/share/MusicSpin/ffmpeg` (Linux), `~/Library/Application Support/MusicSpin/ffmpeg` (macOS)
4. Homebrew on macOS: `/opt/homebrew/opt/ffmpeg/lib`, `/usr/local/opt/ffmpeg/lib`, `/opt/homebrew/lib`, `/usr/local/lib`
5. the OS library path

On macOS, or when a build was made without the FFmpeg download:

| OS | How to get FFmpeg 9.1 |
|---|---|
| Linux | `./eng/get-ffmpeg.sh` downloads the BtbN LGPL shared build to `~/.local/share/MusicSpin/ffmpeg`. Most distributions still ship 7.x/8.x (Debian 13: 7.1). |
| Windows | `./eng/get-ffmpeg.ps1` (BtbN LGPL shared build) installs it to `%LOCALAPPDATA%\MusicSpin\ffmpeg` |
| macOS | `brew install ffmpeg` (9.x). Homebrew's build is GPL: fine for local use, but don't redistribute it |

`music-spin doctor` shows which FFmpeg was loaded, its version and its license.

## First steps

```console
$ ./music-spin doctor                       # check FFmpeg, audio output and the data folder
$ ./music-spin info "~/Music/Nils Frahm/Spaces/02 Says.flac"
$ ./music-spin library add ~/Music
$ ./music-spin library scan
$ ./music-spin albums
$ ./music-spin play --album spaces          # starts the background player and returns at once
$ ./music-spin status
$ ./music-spin pause
$ ./music-spin quit
```

What a published linux-x64 build prints. `<version>` is the build's version and `<commit>` is its source revision:

```console
$ music-spin doctor
music-spin <version>+<commit> on .NET 10.0.12, Debian GNU/Linux 13 (trixie) (linux-x64)
  [ok]   FFmpeg n9.0.2-23-g27b46f0fbc-20261008, license: LGPL version 3 or later (/home/me/MusicSpin/ffmpeg)
  [ok]   Audio: miniaudio (PulseAudio), 1 playback device(s)
  [ok]   Data: /home/me/MusicSpin/.usrdata (portable)

$ music-spin info "Music/Nils Frahm/Spaces/02 Says.flac"
/home/me/Music/Nils Frahm/Spaces/02 Says.flac
  FLAC · 24-bit / 96 kHz · 2 ch (stereo) · 4:00 · hi-res
  container: flac, codec: flac (FLAC (Free Lossless Audio Codec)), sample format: s32
  bit rate: 846 kbps
  album: Spaces
  artist: Nils Frahm
  date: 2013
  encoder: Lavf61.7.103
  title: Says
  track: 2

$ music-spin albums
Hania Rani - Esja (2019)  2 track(s), flac  [857ab358-9bbf-8c36-8522-83c9a2c33962]
Nils Frahm - Spaces (2013)  3 track(s), flac, hi-res  [9f1c0d6e-3b52-8a47-b1d0-6c2e9a7f4b13]
(1-2 of 2)
```

Add `--json` to any command for machine-readable output (see [AI agents](ai-agents.md)).

## The desktop app

`MusicSpin` is the window. It shows your albums, Now Playing, radio and settings, and it uses the same player and the same library as `music-spin`. With no music yet, it asks you to add a folder.
