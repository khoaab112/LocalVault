param(
    [string]$OutputDir = "publish\release"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$FullOut = Join-Path $RepoRoot $OutputDir
$PayloadDir = Join-Path $FullOut "payload"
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
[xml]$propsXml = Get-Content (Join-Path $RepoRoot "Directory.Build.props")
$appVersion = $propsXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = "0.1.0" }
$verJson = @{ version = $appVersion; builtAtUtc = (Get-Date).ToUniversalTime().ToString("o") } | ConvertTo-Json
Set-Content -Path (Join-Path $PayloadAppDir "version.json") -Value $verJson -Encoding UTF8
Write-Output "Wrote version.json (v$appVersion)"

$ffmpegCmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
$ffprobeCmd = Get-Command ffprobe -ErrorAction SilentlyContinue
if ($ffmpegCmd -and $ffprobeCmd) {
    $ffmpegOut = Join-Path $PayloadAppDir "tools\ffmpeg"
    New-Item -ItemType Directory -Path $ffmpegOut -Force | Out-Null
    Copy-Item $ffmpegCmd.Source (Join-Path $ffmpegOut "ffmpeg.exe") -Force
    Copy-Item $ffprobeCmd.Source (Join-Path $ffmpegOut "ffprobe.exe") -Force
    Write-Output "Bundled ffmpeg.exe & ffprobe.exe into $ffmpegOut"
} else {
    Write-Warning "FFmpeg/ffprobe not found in PATH; skipped bundling."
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

Write-Output "=== [4/4] Publishing LocalVault.Setup (self-contained win-x64) ==="
dotnet publish (Join-Path $RepoRoot "src\LocalVault.Setup\LocalVault.Setup.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -o $FullOut
if ($LASTEXITCODE -ne 0) { throw "Publish LocalVault.Setup failed." }

Write-Output "=== DONE ==="
Write-Output "Setup Deployer : $(Join-Path $FullOut 'LocalVault.Setup.exe')"
Write-Output "Portable Payload: $PayloadDir"
