$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$AppProject = Join-Path $Root "src\StudySuit.PdfReader\StudySuit.PdfReader.csproj"
$IssScript = Join-Path $Root "installer\InkWeaver-v3.iss"
$StagingDir = Join-Path $Root "installer\_staging_app"
$DistDir = Join-Path $Root "dist"

Write-Host "=== InkWeaver v3 Inno Setup Release Builder ===" -ForegroundColor Cyan

$IsccCandidates = @(
    (Get-Command "iscc" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$IsccExe = $IsccCandidates | Select-Object -First 1
if (-not $IsccExe) {
    throw "Inno Setup 6 (ISCC.exe) was not found. Install it via: winget install JRSoftware.InnoSetup"
}
Write-Host "Using Inno Setup Compiler: $IsccExe" -ForegroundColor Gray

if (Test-Path $StagingDir) { Remove-Item -Recurse -Force $StagingDir }
if (!(Test-Path $DistDir)) { New-Item -ItemType Directory -Path $DistDir | Out-Null }

Write-Host "[1/3] Publishing InkWeaver v3 (Release, win-x64, self-contained, ReadyToRun)..." -ForegroundColor Yellow
dotnet publish $AppProject `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $StagingDir

if ($LASTEXITCODE -ne 0) { throw "App publish failed." }

# Remove any stray debug symbols
Get-ChildItem -Path $StagingDir -Filter "*.pdb" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[2/3] Compiling Inno Setup installer (InkWeaver-v3-Setup.exe)..." -ForegroundColor Yellow
& $IsccExe $IssScript
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }

Write-Host "[3/3] Cleaning staging files..." -ForegroundColor Yellow
Remove-Item -Recurse -Force $StagingDir -ErrorAction SilentlyContinue

$FinalExe = Join-Path $DistDir "InkWeaver-v3-Setup.exe"
$finalMb = [math]::Round((Get-Item $FinalExe).Length / 1MB, 2)
Write-Host "SUCCESS! Created Inno Setup installer: $FinalExe ($finalMb MB)" -ForegroundColor Green
