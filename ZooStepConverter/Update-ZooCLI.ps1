# Installs the latest Zoo CLI. The download is verified first, and the old version is restored if anything fails.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # the progress bar makes Invoke-WebRequest very slow
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$url = 'https://github.com/KittyCAD/cli/releases/latest/download/zoo-x86_64-pc-windows-gnu'
$zooDir = Join-Path $env:LOCALAPPDATA 'Zoo'
$zooExe = Join-Path $zooDir 'zoo.exe'
$download = Join-Path $zooDir 'zoo.download.exe'
$backup = "$zooExe.$([guid]::NewGuid().ToString('N')).old"

try {
    New-Item -ItemType Directory -Path $zooDir -Force | Out-Null
    # Backups an earlier update could not delete because the old version was still running
    Remove-Item "$zooExe*.old" -Force -ErrorAction SilentlyContinue

    Write-Host '[1/3] Downloading the latest Zoo CLI (over 100 MB, this can take a while)...' -ForegroundColor Cyan
    $hashFile = "$download.sha256"
    Invoke-WebRequest "$url.sha256" -OutFile $hashFile -UseBasicParsing
    $expected = ((Get-Content $hashFile -Raw).Trim() -split '\s+')[0]
    Remove-Item $hashFile -Force
    Invoke-WebRequest $url -OutFile $download -UseBasicParsing

    Write-Host '[2/3] Verifying the download...' -ForegroundColor Cyan
    if ((Get-FileHash $download -Algorithm SHA256).Hash -ne $expected) {
        throw "The download does not match Zoo's published checksum."
    }

    Write-Host '[3/3] Replacing zoo.exe...' -ForegroundColor Cyan
    # A running .exe cannot be overwritten but can be renamed, so move it aside first
    if (Test-Path $zooExe) { Move-Item $zooExe $backup }
    try { Move-Item $download $zooExe }
    catch {
        if (Test-Path $backup) { Move-Item $backup $zooExe }
        throw
    }
    Remove-Item $backup -Force -ErrorAction SilentlyContinue
}
catch {
    Remove-Item $download -Force -ErrorAction SilentlyContinue
    Write-Host "Update failed: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Your existing Zoo CLI, if any, was kept.'
    exit 1
}

Write-Host 'Zoo CLI updated successfully!' -ForegroundColor Green
& $zooExe version
