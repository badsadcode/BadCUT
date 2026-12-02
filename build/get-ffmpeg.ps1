# Downloads a pinned-major FFmpeg Windows build (BtbN, GPL, shared DLLs) into the given folder.
# Resolves the newest "ffmpeg-n<major>.<minor>-latest-win64-gpl-shared" asset via the GitHub API
# and falls back to the master build. Prints the version it installed.
param([Parameter(Mandatory)] [string] $Destination)
$ErrorActionPreference = 'Stop'
$headers = @{ 'User-Agent' = 'noorcut-ci' }
if ($env:GITHUB_TOKEN) { $headers['Authorization'] = "Bearer $env:GITHUB_TOKEN" }
$release = Invoke-RestMethod -Headers $headers -Uri 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/tags/latest'
$asset = $release.assets |
    Where-Object { $_.name -match '^ffmpeg-n\d+\.\d+-latest-win64-gpl-shared-[\d.]+\.zip$' } |
    Sort-Object { if ($_.name -match '^ffmpeg-n(\d+)\.(\d+)-') { [version]"$($Matches[1]).$($Matches[2])" } } -Descending |
    Select-Object -First 1
if (-not $asset) { $asset = $release.assets | Where-Object { $_.name -eq 'ffmpeg-master-latest-win64-gpl-shared.zip' } }
Write-Host "Downloading $($asset.name)"
$zip = Join-Path $env:RUNNER_TEMP 'ffmpeg.zip'
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip
$tmp = Join-Path $env:RUNNER_TEMP 'ffmpeg-extract'
Expand-Archive -Path $zip -DestinationPath $tmp -Force
$bin = Get-ChildItem -Path $tmp -Recurse -Filter ffmpeg.exe | Select-Object -First 1
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
Copy-Item -Path (Join-Path $bin.DirectoryName '*') -Destination $Destination -Recurse -Force
$license = Get-ChildItem -Path $tmp -Recurse -Filter 'LICENSE*' | Select-Object -First 1
if ($license) { Copy-Item $license.FullName (Join-Path $Destination 'FFMPEG-LICENSE.txt') }
"Source: $($asset.browser_download_url)" | Out-File (Join-Path $Destination 'FFMPEG-SOURCE.txt')
& (Join-Path $Destination 'ffmpeg.exe') -hide_banner -version | Select-Object -First 1
