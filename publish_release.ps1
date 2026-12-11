param(
    [string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "PulseOverlay"),
    [string]$ShazamExe = ""
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

Write-Host "==> 1/4: Repacking browser extension..." -ForegroundColor Cyan
Push-Location (Join-Path $PSScriptRoot "browser-extension")
python build-xpi.py
Pop-Location
if ($LASTEXITCODE -ne 0) { throw "Failed to build browser extension." }

if (-not $ShazamExe -or -not (Test-Path $ShazamExe)) {
    Write-Host "==> 2/4: Building standalone shazam_worker.exe into TEMP..." -ForegroundColor Cyan
    $pyWork = Join-Path $env:TEMP "pulseoverlay_shazam_pyinstaller"
    New-Item -ItemType Directory -Force -Path $pyWork | Out-Null
    python -m PyInstaller --noconfirm --clean --onefile --noconsole --name shazam_worker `
        --workpath (Join-Path $pyWork "work") `
        --distpath (Join-Path $pyWork "dist") `
        --specpath $pyWork `
        --collect-all shazamio --collect-all shazamio_core `
        (Join-Path $PSScriptRoot "shazam_worker.py")
    if ($LASTEXITCODE -ne 0) { throw "PyInstaller build failed." }
    $ShazamExe = Join-Path $pyWork "dist\shazam_worker.exe"
} else {
    Write-Host "==> 2/4: Reusing prebuilt shazam_worker.exe: $ShazamExe" -ForegroundColor Cyan
}

Write-Host "==> 3/4: Publishing self-contained PulseOverlay.exe to $OutDir..." -ForegroundColor Cyan
$running = Get-Process PulseOverlay -ErrorAction SilentlyContinue
if ($running) {
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep -Milliseconds 600
    Get-Process PulseOverlay -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

if (Test-Path $OutDir) {
    Remove-Item -Recurse -Force $OutDir
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

dotnet publish (Join-Path $PSScriptRoot "PulseOverlay.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $OutDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "==> 4/4: Copying shazam_worker.exe and README.md..." -ForegroundColor Cyan
Copy-Item -Force $ShazamExe (Join-Path $OutDir "shazam_worker.exe")
Copy-Item -Force (Join-Path $PSScriptRoot "README.md") (Join-Path $OutDir "README.md")
Remove-Item (Join-Path $OutDir "*.pdb"), (Join-Path $OutDir "*.xml") -Force -ErrorAction SilentlyContinue

Write-Host "[OK] Standalone release is ready at: $OutDir" -ForegroundColor Green
