# Third-party notices

MusicSpin itself is licensed under the GNU GPL, version 3 or later (see `LICENSE` and `LICENSE-EXCEPTION.txt`). Release builds contain or load the components below.

| Component | License | How it ships |
|---|---|---|
| [FFmpeg](https://ffmpeg.org) (libavcodec, libavformat, libavutil, libswresample) | LGPL-2.1-or-later / LGPL-3.0-or-later (LGPL builds only) | Separate shared libraries in `ffmpeg/` next to the executable (or installed by the user / found on the system). Never linked into MusicSpin; replace them with any ABI-compatible FFmpeg 9.x build. The helper scripts download BtbN's FFmpeg 9.1 LGPL shared build. Source: https://ffmpeg.org/download.html, build scripts: https://github.com/BtbN/FFmpeg-Builds |
| [TagLib#](https://github.com/mono/taglib-sharp) (TagLibSharp 2.3.0) | LGPL-2.1-only | Separate `TagLibSharp.dll` next to the executable (excluded from the single-file bundle so it can be replaced). Source: https://github.com/mono/taglib-sharp |
| [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) 9.0.1.1 | MIT | Inside the executable |
| [miniaudio](https://miniaud.io) 0.11.25 | Public domain / MIT-0 | Compiled into the native `msaudio` library (native/msaudio), inside the executable, extracted on first run. License: native/msaudio/miniaudio/LICENSE |
| [libsamplerate](https://libsndfile.github.io/libsamplerate/) 0.2.2 | BSD-2-Clause | Compiled into the native `msaudio` library (native/msaudio), inside the executable; the shared-mode sample-rate converter. License: native/msaudio/libsamplerate/COPYING |
| [LiteDB](https://github.com/litedb-org/LiteDB) 5.0.21 | MIT | Inside the executable |
| [System.CommandLine](https://github.com/dotnet/command-line-api) | MIT | Inside the CLI executable |
| [ModelContextProtocol.Core](https://github.com/modelcontextprotocol/csharp-sdk) 2.2.0 (official MCP C# SDK) | Apache-2.0 | Inside the CLI executable (`music-spin mcp`) |
| Microsoft.Extensions.AI.Abstractions, Microsoft.Extensions.Logging.Abstractions (MCP SDK dependencies) | MIT | Inside the CLI executable |
| [Avalonia](https://avaloniaui.net) 12, SkiaSharp, HarfBuzzSharp | MIT | Inside the desktop app executable |
| [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) 0.94 (also used by Avalonia.FreeDesktop) | MIT | Inside the desktop app executable (the Linux MPRIS media controls) |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) 8.4 | MIT | Inside the desktop app executable |
| [Fluent UI System Icons](https://github.com/microsoft/fluentui-system-icons) (@fluentui/svg-icons 1.1.348) | MIT | Selected vector paths in the desktop app executable (license text below) |
| [IBM Plex Sans](https://github.com/IBM/plex) font (Regular, Medium, SemiBold, Bold, v2.0.0) | SIL Open Font License 1.1 (`src/MusicSpin.App/Assets/Fonts/OFL-IBMPlexSans.txt`) | Inside the desktop app executable (the desktop app's UI font) |
| [Inter](https://rsms.me/inter/) font (via Avalonia.Fonts.Inter) | SIL Open Font License 1.1 | Inside the desktop app executable (turntable deck markings and fallback) |
| [Cormorant Garamond](https://github.com/CatharsisFonts/Cormorant) font (Regular, v4.002) | SIL Open Font License 1.1 (`src/MusicSpin.App/Assets/Fonts/OFL-CormorantGaramond.txt`) | Inside the desktop app executable (the Walnut & Brass turntable's name plate) |
| [Barlow Semi Condensed](https://github.com/jpt/barlow) font (Regular, SemiBold) | SIL Open Font License 1.1 (`src/MusicSpin.App/Assets/Fonts/OFL-BarlowSemiCondensed.txt`) | Inside the desktop app executable (the Carbon Signal turntable's name and speed readout) |
| [Svg.Controls.Avalonia](https://github.com/wieslawsoltes/Svg.Skia) 12.0, Svg.Model, Svg.SceneGraph, ShimSkiaSharp 5.2 | MIT | Inside the desktop app executable (draws the turntable designs) |
| Svg.Custom 5.2 (Svg.Skia's build of [SVG.NET](https://github.com/svg-net/SVG)) | Microsoft Public License (MS-PL) | Inside the desktop app executable (parses the turntable designs' SVG). MS-PL is not GPL-compatible, so `LICENSE-EXCEPTION.txt` grants an additional permission (GPLv3 section 7) to combine MusicSpin with it |
| [ExCSS](https://github.com/TylerBrinks/ExCSS) 4.3 | MIT | Inside the desktop app executable (Svg.Custom's CSS parser) |
| .NET runtime | MIT | Inside the executables (self-contained) |

## LGPL notes

The LGPL requires that users can replace the LGPL library with a modified version. MusicSpin therefore never embeds
LGPL code in its single-file executables:

- FFmpeg is loaded at runtime from `MUSICSPIN_FFMPEG_PATH`, then `ffmpeg/` next to the executable, the per-user
  install (`eng/get-ffmpeg.*`), Homebrew (macOS) and the system library path. Drop in another FFmpeg 9.x shared build
  to replace it.
- `TagLibSharp.dll` is a loose file next to the executable; replace it with a compatible build.

Only redistribute LGPL FFmpeg builds (`--enable-gpl`/`--enable-nonfree` builds must not be shipped with MusicSpin).
`music-spin doctor` shows the license of the FFmpeg build it loaded.

## Fluent UI System Icons

MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
