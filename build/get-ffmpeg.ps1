# Downloads a pinned-major FFmpeg Windows build (BtbN, GPL, shared DLLs) into the given folder.
# Picks the newest "ffmpeg-n<Major>.<minor>-latest-win64-gpl-shared" asset via the GitHub API.
# The major MUST match the FFmpeg.AutoGen bindings used by BadCut.Decode (see Directory.Packages / the csproj):
# in-process decoding loads these DLLs, and a different major has a different ABI. No "master" fallback for that reason.
# Prints the version it installed. Works on CI (RUNNER_TEMP) and locally (system temp).
param(
    [Parameter(Mandatory)] [string] $Destination,
    [int] $Major = 9
)
$ErrorActionPreference = 'Stop'
$headers = @{ 'User-Agent' = 'badcut-ci' }
if ($env:GITHUB_TOKEN) { $headers['Authorization'] = "Bearer $env:GITHUB_TOKEN" }
$temp = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$release = Invoke-RestMethod -Headers $headers -Uri 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/tags/latest'
$asset = $release.assets |
    Where-Object { $_.name -match "^ffmpeg-n$Major\.\d+-latest-win64-gpl-shared-[\d.]+\.zip$" } |
    Sort-Object { if ($_.name -match '^ffmpeg-n(\d+)\.(\d+)-') { [version]"$($Matches[1]).$($Matches[2])" } } -Descending |
    Select-Object -First 1
if (-not $asset) { throw "No FFmpeg $Major.x shared build found in BtbN/FFmpeg-Builds 'latest'. Update -Major together with the FFmpeg.AutoGen package." }
Write-Host "Downloading $($asset.name)"
$zip = Join-Path $temp "ffmpeg-$Major.zip"
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip
$tmp = Join-Path $temp "ffmpeg-$Major-extract"
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }
Expand-Archive -Path $zip -DestinationPath $tmp -Force
$bin = Get-ChildItem -Path $tmp -Recurse -Filter ffmpeg.exe | Select-Object -First 1
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
Copy-Item -Path (Join-Path $bin.DirectoryName '*') -Destination $Destination -Recurse -Force
$license = Get-ChildItem -Path $tmp -Recurse -Filter 'LICENSE*' | Select-Object -First 1
if ($license) { Copy-Item $license.FullName (Join-Path $Destination 'FFMPEG-LICENSE.txt') }
"Source: $($asset.browser_download_url)" | Out-File (Join-Path $Destination 'FFMPEG-SOURCE.txt')
Remove-Item -Force $zip
Remove-Item -Recurse -Force $tmp
# Capture first, then print: piping into Select-Object -First kills ffmpeg early (exit 255 fails the CI step).
$version = & (Join-Path $Destination 'ffmpeg.exe') -hide_banner -version
$version[0]
exit 0
