param(
    [string]$OutputDir = "publish\release"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FullOut = Join-Path $RepoRoot $OutputDir

[xml]$propsXml = Get-Content (Join-Path $RepoRoot "Directory.Build.props")
$appVersion = $propsXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = "0.1.0" }

$InstallerDir = Join-Path $FullOut "LocalVault-Setup-v$appVersion"
$PayloadDir = Join-Path $InstallerDir "payload"
$PayloadAppDir = Join-Path $PayloadDir "app"

Write-Output "=== [1/4] Cleaning output: $FullOut ==="
if (Test-Path $FullOut) { Remove-Item -Recurse -Force $FullOut }
New-Item -ItemType Directory -Path $PayloadAppDir -Force | Out-Null

Write-Output "=== [2/4] Publishing LocalVault.App (self-contained win-x64) ==="
dotnet publish (Join-Path $RepoRoot "src\LocalVault.App\LocalVault.App.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -o $PayloadAppDir
if ($LASTEXITCODE -ne 0) { throw "Publish LocalVault.App failed." }

# Loại bỏ kiến trúc LibVLC không cần thiết trên win-x64 (tiết kiệm ~190 MB)
foreach ($unusedArch in @("win-x86", "win-arm64")) {
    $unusedPath = Join-Path $PayloadAppDir "libvlc\$unusedArch"
    if (Test-Path $unusedPath) {
        Remove-Item -Recurse -Force $unusedPath
        Write-Output "Removed unused LibVLC arch folder: $unusedArch"
    }
}

Write-Output "=== [2b/4] Writing app version.json & bundling FFmpeg/ffprobe ==="
$verJson = @{ version = $appVersion; builtAtUtc = (Get-Date).ToUniversalTime().ToString("o") } | ConvertTo-Json
Set-Content -Path (Join-Path $PayloadAppDir "version.json") -Value $verJson -Encoding UTF8
Write-Output "Wrote version.json (v$appVersion)"

$ffmpegPath = (Get-Command ffmpeg -ErrorAction SilentlyContinue).Source
$ffprobePath = (Get-Command ffprobe -ErrorAction SilentlyContinue).Source
if (-not $ffmpegPath -or -not $ffprobePath) {
    $wingetRoot = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet"
    if (Test-Path $wingetRoot) {
        if (-not $ffmpegPath) {
            $ffmpegPath = (Get-ChildItem $wingetRoot -Filter "ffmpeg.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
        }
        if (-not $ffprobePath) {
            $ffprobePath = (Get-ChildItem $wingetRoot -Filter "ffprobe.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
        }
    }
}

if ($ffmpegPath -and $ffprobePath -and (Test-Path $ffmpegPath) -and (Test-Path $ffprobePath)) {
    $ffmpegOut = Join-Path $PayloadAppDir "tools\ffmpeg"
    New-Item -ItemType Directory -Path $ffmpegOut -Force | Out-Null
    Copy-Item $ffmpegPath (Join-Path $ffmpegOut "ffmpeg.exe") -Force
    Copy-Item $ffprobePath (Join-Path $ffmpegOut "ffprobe.exe") -Force
    Write-Output "Bundled ffmpeg.exe & ffprobe.exe into $ffmpegOut"
} else {
    Write-Warning "FFmpeg/ffprobe not found in PATH or WinGet; skipped bundling."
}

$localModelsDir = Join-Path $RepoRoot "models"
$payloadModelsDir = Join-Path $PayloadDir "models"
if (Test-Path $localModelsDir) {
    Copy-Item -Path $localModelsDir -Destination $payloadModelsDir -Recurse -Force
    Write-Output "Bundled Local AI models into $payloadModelsDir"
}

Write-Output "=== [3/4] Compiling lightweight LocalVault.exe Launcher (~8 KB, net48) ==="
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
$launcherSrc = Join-Path $RepoRoot "src\LocalVault.Launcher\Program.cs"
$launcherOut = Join-Path $PayloadDir "LocalVault.exe"
$appIcon = Join-Path $RepoRoot "assets\app.ico"
if (Test-Path $appIcon) {
    & $csc /nologo /target:winexe /optimize+ "/win32icon:$appIcon" /reference:System.Windows.Forms.dll /out:$launcherOut $launcherSrc
} else {
    & $csc /nologo /target:winexe /optimize+ /reference:System.Windows.Forms.dll /out:$launcherOut $launcherSrc
}
if ($LASTEXITCODE -ne 0) { throw "Launcher compilation failed." }

Write-Output "=== [4/4] Publishing LocalVault.Setup (single-file self-contained win-x64) ==="
dotnet publish (Join-Path $RepoRoot "src\LocalVault.Setup\LocalVault.Setup.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $InstallerDir
if ($LASTEXITCODE -ne 0) { throw "Publish LocalVault.Setup failed." }

# Dọn sạch mọi file .pdb / .lib thừa trong thư mục bộ cài (chỉ còn đúng LocalVault.Setup.exe + payload\)
Get-ChildItem -Path $InstallerDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Extension -in ".pdb", ".lib" } | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Output "=== [4b/4] Creating lightweight GitHub Release update zip ==="
$UpdateZipName = "LocalVault-v$appVersion-update.zip"
$UpdateZipPath = Join-Path $FullOut $UpdateZipName
$UpdateStageDir = Join-Path $FullOut "_update_stage"
if (Test-Path $UpdateStageDir) { Remove-Item -Recurse -Force $UpdateStageDir }
New-Item -ItemType Directory -Path $UpdateStageDir -Force | Out-Null
Copy-Item $PayloadAppDir (Join-Path $UpdateStageDir "app") -Recurse -Force
Copy-Item $launcherOut (Join-Path $UpdateStageDir "LocalVault.exe") -Force
if (Test-Path $UpdateZipPath) { Remove-Item -Force $UpdateZipPath }
Compress-Archive -Path (Join-Path $UpdateStageDir "*") -DestinationPath $UpdateZipPath -CompressionLevel Optimal
Remove-Item -Recurse -Force $UpdateStageDir

Write-Output "=== DONE ==="
Write-Output "Installer Folder: $InstallerDir"
Write-Output "Setup Deployer  : $(Join-Path $InstallerDir 'LocalVault.Setup.exe')"
Write-Output "Portable Payload: $PayloadDir"
Write-Output "Update Package  : $UpdateZipPath"
