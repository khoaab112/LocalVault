param(
    [string]$OutputDir = "publish\release",
    [switch]$SkipBuild,
    [switch]$SkipAndroid
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$RepoRoot = Split-Path -Parent $PSScriptRoot
$FullOut = Join-Path $RepoRoot $OutputDir

[xml]$propsXml = Get-Content (Join-Path $RepoRoot "Directory.Build.props")
$appVersion = $propsXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = "0.1.0" }

$InstallerDir = Join-Path $FullOut "LocalVault-Setup-v$appVersion"
$PayloadDir = Join-Path $InstallerDir "payload"
$PayloadAppDir = Join-Path $PayloadDir "app"
$LauncherOut = Join-Path $PayloadDir "LocalVault.exe"

# SkipBuild reuses build-local.ps1 output (Windows only). Gradle handles incremental APK builds.
if (-not $SkipAndroid) {
    $AndroidDir = Join-Path $RepoRoot "android"
    $hasReleaseKeystore = -not [string]::IsNullOrWhiteSpace($env:LOCALVAULT_KEYSTORE_PATH) -and (Test-Path -LiteralPath $env:LOCALVAULT_KEYSTORE_PATH -PathType Leaf)
    $apkVariant = if ($hasReleaseKeystore) { "release" } else { "debug" }
    $gradleTask = if ($hasReleaseKeystore) { "assembleRelease" } else { "assembleDebug" }
    Write-Output "=== Building LocalVault Sync Android APK ($apkVariant) ==="
    if (-not $hasReleaseKeystore) {
        Write-Warning "LOCALVAULT_KEYSTORE_PATH chưa được cấu hình -> đang đóng gói bản APK debug (không dùng để phát hành công khai)."
    }
    & (Join-Path $AndroidDir "gradlew.bat") -p $AndroidDir $gradleTask
    if ($LASTEXITCODE -ne 0) { throw "Android $gradleTask failed." }

    $ApkDir = Join-Path $AndroidDir "build\outputs\apk\$apkVariant"
    $metadata = Get-Content -LiteralPath (Join-Path $ApkDir "output-metadata.json") -Raw | ConvertFrom-Json
    if ($metadata.applicationId -ne "vault.sync" -or $metadata.variantName -ne $apkVariant -or
        $metadata.elements.Count -ne 1 -or $metadata.elements[0].versionName -ne $appVersion) {
        throw "Expected one LocalVault Sync $apkVariant APK matching Windows v$appVersion."
    }
    $ApkSource = Join-Path $ApkDir ([System.IO.Path]::GetFileName($metadata.elements[0].outputFile))
    if (-not (Test-Path -LiteralPath $ApkSource -PathType Leaf)) { throw "Missing APK: $ApkSource" }
    $ApkPath = Join-Path $FullOut "LocalVault-Sync-v$appVersion-$apkVariant.apk"
}

if (-not $SkipBuild -or -not (Test-Path $PayloadAppDir) -or -not (Test-Path $LauncherOut)) {
    & (Join-Path $PSScriptRoot "build-local.ps1") -OutputDir $OutputDir
    if ($LASTEXITCODE -ne 0) { throw "build-local.ps1 failed." }
} else {
    Write-Output "=== Reusing existing local build: $InstallerDir ==="
}

Write-Output "=== [1/2] Creating lightweight GitHub Release update ZIP ==="
$UpdateZipName = "LocalVault-v$appVersion-update.zip"
$UpdateZipPath = Join-Path $FullOut $UpdateZipName
$UpdateStageDir = Join-Path $FullOut "_update_stage"
if (Test-Path $UpdateStageDir) { Remove-Item -Recurse -Force $UpdateStageDir }
New-Item -ItemType Directory -Path $UpdateStageDir -Force | Out-Null
Copy-Item $PayloadAppDir (Join-Path $UpdateStageDir "app") -Recurse -Force
Copy-Item $LauncherOut (Join-Path $UpdateStageDir "LocalVault.exe") -Force
if (Test-Path $UpdateZipPath) { Remove-Item -Force $UpdateZipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $UpdateStageDir,
    $UpdateZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
Remove-Item -Recurse -Force $UpdateStageDir

Write-Output "=== [2/2] Creating full GitHub Release Setup ZIP ==="
$SetupZipName = "LocalVault-Setup-v$appVersion.zip"
$SetupZipPath = Join-Path $FullOut $SetupZipName
if (Test-Path $SetupZipPath) { Remove-Item -Force $SetupZipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $InstallerDir,
    $SetupZipPath,
    [System.IO.Compression.CompressionLevel]::Fastest,
    $true)

$updateMb = [math]::Round((Get-Item $UpdateZipPath).Length / 1MB, 1)
$setupMb = [math]::Round((Get-Item $SetupZipPath).Length / 1MB, 1)

if (-not $SkipAndroid) {
    Copy-Item -LiteralPath $ApkSource -Destination $ApkPath -Force
    $apkMb = [math]::Round((Get-Item -LiteralPath $ApkPath).Length / 1MB, 1)
    Write-Output "Android APK (debug): $ApkPath ($apkMb MB)"
}
Write-Output "=== DONE (RELEASE PACKAGES) ==="
Write-Output "Full Setup ZIP  : $SetupZipPath ($setupMb MB)"
Write-Output "Update ZIP      : $UpdateZipPath ($updateMb MB)"
