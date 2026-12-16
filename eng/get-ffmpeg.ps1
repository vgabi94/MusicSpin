<#
.SYNOPSIS
  Installs the FFmpeg shared DLLs MusicSpin loads at runtime (FFmpeg 9.1 LGPL, same sonames as FFmpeg.AutoGen 9.0.x)
  from https://github.com/BtbN/FFmpeg-Builds into %LOCALAPPDATA%\MusicSpin\ffmpeg (found automatically).
.PARAMETER Destination
  Optional target directory. If you use a custom one, set MUSICSPIN_FFMPEG_PATH to its bin folder.
#>
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'MusicSpin\ffmpeg')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Resolve-FFmpegAsset([string] $Arch, [string] $Series) {
    $headers = @{ 'User-Agent' = 'MusicSpin'; 'Accept' = 'application/vnd.github+json' }
    $token = if ($env:GITHUB_TOKEN) { $env:GITHUB_TOKEN } elseif ($env:GH_TOKEN) { $env:GH_TOKEN } else { $null }
    if ($token) { $headers['Authorization'] = "Bearer $token" }
    $pattern = "^ffmpeg-n$([regex]::Escape($Series))-.*-$([regex]::Escape($Arch))-lgpl-shared-$([regex]::Escape($Series))\.zip$"
    $releases = Invoke-RestMethod 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases?per_page=10' -Headers $headers
    foreach ($release in $releases) {
        $asset = $release.assets | Where-Object { $_.name -match $pattern } | Select-Object -First 1
        if ($asset) { return $asset.browser_download_url }
    }
    throw "No FFmpeg $Series ($Arch, lgpl-shared) asset found in recent BtbN/FFmpeg-Builds releases."
}

$series = '9.1'
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'winarm64' } else { 'win64' }
$name = "ffmpeg-n$series-latest-$arch-lgpl-shared-$series"
$url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$name.zip"

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ([System.Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $archive = Join-Path $tmp 'ffmpeg.zip'
    Write-Host "Downloading $url"
    try {
        Invoke-WebRequest -Uri $url -OutFile $archive
    }
    catch {
        $fallback = Resolve-FFmpegAsset $arch $series
        Write-Host "Floating 'latest' unavailable; downloading $fallback"
        Invoke-WebRequest -Uri $fallback -OutFile $archive
    }
    Expand-Archive -Path $archive -DestinationPath $tmp
    $extracted = Get-ChildItem $tmp -Directory | Select-Object -First 1
    if (-not $extracted) { throw "No extracted FFmpeg directory found in $archive" }
    if (Test-Path $Destination) { Remove-Item -Recurse -Force $Destination }
    New-Item -ItemType Directory -Force -Path (Split-Path $Destination) | Out-Null
    Move-Item $extracted.FullName $Destination
    Write-Host "FFmpeg $series (LGPL, shared) installed to $Destination"
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
