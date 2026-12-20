# MusicSpin documentation

MusicSpin is a GPL-licensed (GPL-3.0-or-later), cross-platform hi-res music player. It is made of a desktop app (`MusicSpin`) and a command-line tool (`music-spin`). The CLI is designed so that both people and AI agents can script it. The desktop app and the command line both work today and are built and tested on Linux, Windows and macOS in CI.

These pages describe what the code does **today**. Anything not implemented yet is marked **Planned**.

## For users

| Page | What it covers |
|---|---|
| [Getting started](getting-started.md) | Download, the portable folder layout, the data folder (`.usrdata` by default), the FFmpeg folder, first commands |
| [CLI reference](cli-reference.md) | Every command and option, `--json` output, exit codes |
| [Music library](library.md) | Scanning, change detection, renames/moves and relocate, stored metadata, search/filter semantics, `library check` |
| [Playback](playback.md) | Formats, hi-res and bit-perfect output, exclusive mode, DSD, the background player, the queue, repeat and shuffle |
| [Diagnostics](diagnostics.md) | `doctor`, `devices`, logs, common problems and fixes |

## For AI agents and integrators

| Page | What it covers |
|---|---|
| [AI agents](ai-agents.md) | JSON conventions, a background-player workflow, the `serve` JSON-lines protocol |
| [MCP server](mcp.md) | `music-spin mcp`: transport, client configuration (Claude Desktop, Cursor, Grok CLI, ...), tools and errors |

## For contributors

| Page | What it covers |
|---|---|
| [Architecture](architecture.md) | Projects, Core/App/Cli layering, the audio pipeline, IPC design, the data folder |
| [Building](building.md) | Build, test, publish scripts, the trimming decision, CI and release workflows |
| [Licensing](licensing.md) | GPL-3.0-or-later and its Svg.Custom exception, plus the LGPL obligations for FFmpeg and TagLib# |
| [UI design](design/README.md) | The HTML mockup the desktop app is built from, and how to open it *(repository only; omitted from release archives)* |

## Platform status

| Platform | Status |
|---|---|
| Linux x64 / arm64 | Built, tested (Core, CLI, UI snapshots) and release-smoke-tested on `linux-x64`; `linux-arm64` native `msaudio` and release packages are cross-built on x64 |
| Windows x64 / arm64 | Built, tested (Core, CLI end-to-end named-pipe/detached-spawn/MCP, UI snapshots) and release-smoke-tested on `win-x64`; `win-arm64` native `msaudio` and release packages are cross-built on x64 |
| macOS arm64 / x64 | Built, tested (Core, CLI end-to-end socket/setsid/MCP, UI snapshots) and release-smoke-tested (`MusicSpin.app` + `music-spin`) on `osx-arm64`; `osx-x64` native `msaudio` and release packages are cross-built on arm64 |

Real audio hardware output and native execution on cross-built architectures (`linux-arm64`, `win-arm64`, `osx-x64`) are not verified by CI runners.
