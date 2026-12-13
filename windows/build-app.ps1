# Builds Cellar for Windows into dist\Cellar, creates Cellar-Windows.zip,
# and builds Cellar-Setup.exe if Inno Setup (ISCC.exe) is installed.
param(
    [string]$Version = (Get-Date -Format "yyyy.MM.dd"),
    [switch]$SkipPython
)

$ErrorActionPreference = "Stop"
$WinDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Root = Split-Path -Parent $WinDir
$Dist = Join-Path $Root "dist"
$AppDir = Join-Path $Dist "Cellar"

if (Get-Command python -ErrorAction SilentlyContinue) {
    & python (Join-Path $WinDir "make_icons.py")
}

if (Test-Path $AppDir) { Remove-Item -Recurse -Force $AppDir }
New-Item -ItemType Directory -Force -Path $AppDir | Out-Null

Write-Host "Building Cellar.exe..."
& dotnet build (Join-Path $WinDir "Cellar.csproj") -c Release -o $AppDir --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

# Remove debug symbol files from release folder and ensure WebView2Loader.dll sits next to Cellar.exe.
Get-ChildItem -Path $AppDir -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
$NativeLoader = Join-Path $AppDir "runtimes\win-x64\native\WebView2Loader.dll"
if ((Test-Path $NativeLoader) -and -not (Test-Path (Join-Path $AppDir "WebView2Loader.dll"))) {
    Copy-Item $NativeLoader (Join-Path $AppDir "WebView2Loader.dll")
}

Copy-Item (Join-Path $Root "cellar.py") $AppDir
Copy-Item (Join-Path $Root "ui.html") $AppDir
Copy-Item -Recurse (Join-Path $Root "fonts") (Join-Path $AppDir "fonts")

if (-not $SkipPython) {
    & (Join-Path $WinDir "fetch-python.ps1") -OutDir (Join-Path $AppDir "python")
}

$ZipPath = Join-Path $Dist "Cellar-Windows.zip"
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
Compress-Archive -Path "$AppDir\*" -DestinationPath $ZipPath -CompressionLevel Optimal
Write-Host "Created portable zip: $ZipPath"

$Iscc = Get-Command iscc -ErrorAction SilentlyContinue
if (-not $Iscc) {
    $Candidate = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (Test-Path $Candidate) { $Iscc = Get-Command $Candidate }
}

if ($Iscc) {
    Write-Host "Building installer with Inno Setup..."
    & $Iscc.Source "/DAppVersion=$Version" (Join-Path $WinDir "installer.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed." }
    Write-Host "Created installer in $Dist"
} else {
    Write-Host "Inno Setup (ISCC.exe) not found; skipping Cellar-Setup.exe."
}
