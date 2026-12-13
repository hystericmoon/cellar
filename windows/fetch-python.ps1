# Downloads a standalone Python (python-build-standalone, by Astral) for Windows x64,
# so Cellar works on any Windows PC without Python installed.
param(
    [Parameter(Mandatory = $true)]
    [string]$OutDir
)

$ErrorActionPreference = "Stop"

$Tag = "20261110"
$PyVer = "3.13.18"
$Triple = "x86_64-pc-windows-msvc"
$File = "cpython-$PyVer+$Tag-$Triple-install_only_stripped.tar.gz"
$Base = "https://github.com/astral-sh/python-build-standalone/releases/download/$Tag"

$CacheDir = Join-Path $env:LOCALAPPDATA "Cellar\python-cache\$Tag"
New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null

$ArchivePath = Join-Path $CacheDir $File
$SumsPath = Join-Path $CacheDir "SHA256SUMS"

if (-not (Test-Path $ArchivePath)) {
    Write-Host "Downloading $File..."
    Invoke-WebRequest -Uri "$Base/$File" -OutFile "$ArchivePath.part" -UseBasicParsing
    Move-Item -Force "$ArchivePath.part" $ArchivePath
}

if (-not (Test-Path $SumsPath)) {
    Invoke-WebRequest -Uri "$Base/SHA256SUMS" -OutFile $SumsPath -UseBasicParsing
}

$ExpectedLine = Get-Content $SumsPath | Where-Object { $_ -match (" " + [regex]::Escape($File) + "$") } | Select-Object -First 1
if (-not $ExpectedLine) {
    throw "Could not find checksum for $File in SHA256SUMS."
}
$Want = ($ExpectedLine -split "\s+")[0].ToLowerInvariant()
$Got = (Get-FileHash -Path $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($Want -ne $Got) {
    Remove-Item -Force $ArchivePath -ErrorAction SilentlyContinue
    throw "The Python download did not match its checksum ($Got != $Want)."
}

if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

& tar.exe -xzf $ArchivePath -C $OutDir --strip-components=1
if ($LASTEXITCODE -ne 0) { throw "Failed to extract Python archive." }
if (-not (Test-Path (Join-Path $OutDir "python.exe"))) { throw "python.exe missing after extraction." }

# Cellar uses only the standard library: trim unused modules to keep the app light.
$TrimDirs = @(
    "Lib\test", "Lib\idlelib", "Lib\tkinter", "Lib\turtledemo",
    "Lib\ensurepip", "Lib\site-packages", "tcl", "share", "include"
)
foreach ($d in $TrimDirs) {
    $p = Join-Path $OutDir $d
    if (Test-Path $p) { Remove-Item -Recurse -Force $p }
}
Get-ChildItem -Path $OutDir -Directory -Recurse -Filter "__pycache__" | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "Python $PyVer ready in $OutDir"
