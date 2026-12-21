param(
    [string]$VaultTarget = "K:\LocalVault",
    [string]$SampleDir = "K:\LocalVault_TestSamples",
    [switch]$ResetTestVault
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PayloadApp = Join-Path $RepoRoot "publish\release\payload\app"
$LauncherSrc = Join-Path $RepoRoot "publish\release\payload\LocalVault.exe"

if (-not (Test-Path $PayloadApp)) {
    throw "Chưa có bản publish tại '$PayloadApp'. Hãy chạy .\scripts\publish-portable.ps1 trước."
}

# Fallback sang D:\ nếu ổ K:\ không tồn tại
if (-not (Test-Path (Split-Path -Qualifier $VaultTarget))) {
    $VaultTarget = "D:\LocalVault_Test"
    $SampleDir = "D:\LocalVault_TestSamples"
}

Write-Output "=== [1/4] Đóng cửa sổ LocalVault cũ (nếu đang mở) ==="
foreach ($p in @("LocalVault.App", "LocalVault.Setup")) {
    $proc = Get-Process -Name $p -ErrorAction SilentlyContinue
    if ($proc) {
        Stop-Process -Name $p -Force
        Start-Sleep -Milliseconds 400
    }
}

if ($ResetTestVault -and (Test-Path $VaultTarget)) {
    Write-Output "Resetting test vault: $VaultTarget"
    Remove-Item -Recurse -Force $VaultTarget
}

Write-Output "=== [2/4] Cài đặt / Cập nhật an toàn lên $VaultTarget ==="
New-Item -ItemType Directory -Path $VaultTarget -Force | Out-Null
foreach ($sub in @("data", "media", "thumbnails", "staging\duplicates", "staging\temp", "backups", "models", "logs", "takeout_inbox")) {
    New-Item -ItemType Directory -Path (Join-Path $VaultTarget $sub) -Force | Out-Null
}

# Nếu đã có vault.db -> tự sao lưu trước khi cập nhật app/
$dbPath = Join-Path $VaultTarget "data\vault.db"
if (Test-Path $dbPath) {
    $stamp = (Get-Date).ToUniversalTime().ToString("yyyyMMdd_HHmmss")
    $bakPath = Join-Path $VaultTarget "backups\pre_upgrade_$stamp.db"
    Copy-Item $dbPath $bakPath -Force
    Write-Output "Đã tự động sao lưu DB cũ -> $bakPath"
}

# Thay mới sạch thư mục app/ và LocalVault.exe (không đụng media/data/thumbnails)
$targetApp = Join-Path $VaultTarget "app"
if (Test-Path $targetApp) { Remove-Item -Recurse -Force $targetApp }
Copy-Item -Path $PayloadApp -Destination $targetApp -Recurse -Force
Copy-Item -Path $LauncherSrc -Destination (Join-Path $VaultTarget "LocalVault.exe") -Force
Write-Output "Đã cập nhật xong $VaultTarget"

Write-Output "=== [3/4] Tạo bộ dữ liệu mẫu trực quan tại $SampleDir ==="
if (Test-Path $SampleDir) { Remove-Item -Recurse -Force $SampleDir }
New-Item -ItemType Directory -Path $SampleDir -Force | Out-Null

$pyScript = @"
import os, zipfile, json
from PIL import Image, ImageDraw

base = r'$SampleDir'
b1 = os.path.join(base, '1_Batch_Photos_Video')
b2 = os.path.join(base, '2_Batch_Duplicate_And_Invalid')
b3 = os.path.join(base, '3_Batch_Takeout_2Zips')
for d in (b1, b2, b3):
    os.makedirs(d, exist_ok=True)

def make_img(path, bg, title, subtitle, fmt='JPEG', exif_dt=None, size=(960, 640)):
    img = Image.new('RGB', size, bg)
    draw = ImageDraw.Draw(img)
    w, h = size
    draw.rectangle([24, 24, w-24, h-24], outline=(255, 255, 255), width=6)
    draw.text((52, int(h*0.38)), title, fill=(255, 255, 255))
    draw.text((52, int(h*0.48)), subtitle, fill=(230, 240, 255))
    kwargs = {}
    if fmt == 'JPEG' and exif_dt:
        exif = img.getexif()
        exif[36867] = exif_dt  # DateTimeOriginal
        exif[306] = exif_dt    # DateTime
        exif[271] = 'LocalVaultTestCam'
        exif[272] = 'Pixel 9 Pro'
        kwargs['exif'] = exif.tobytes()
    img.save(path, format=fmt, **kwargs)

# Batch 1: Đa dạng tỷ lệ (dọc 9:16, ngang 16:9, vuông 1:1) + Live Photo + nhiều năm (2026, 2024, 2023)
make_img(os.path.join(b1, 'MVIMG_20261215_LivePortrait.jpg'), (147, 51, 234), 'LIVE PHOTO (9:16)', '2026-12-15 • Icon Live Photo', 'JPEG', '2026:12:15 16:20:00', (540, 960))
make_img(os.path.join(b1, '2026_12_15_WideLandscape.jpg'), (2, 132, 199), 'LANDSCAPE 16:9', '2026-12-15 • Anh ngang rong', 'JPEG', '2026:12:15 16:25:00', (1280, 720))
make_img(os.path.join(b1, '2026_12_14_Portrait.jpg'), (13, 148, 136), 'PORTRAIT 3:4', '2026-12-14 • Anh doc', 'JPEG', '2026:12:14 10:05:00', (600, 800))
img_q1 = os.path.join(b1, '2023_Q1_HaNoi.jpg')
make_img(img_q1, (37, 99, 235), 'HA NOI 2023 Q1', 'EXIF: 2023-02-14 • 16:9', 'JPEG', '2023:02:14 09:30:00', (1280, 720))
make_img(os.path.join(b1, '2024_Q2_BienDaNang.jpg'), (14, 165, 233), 'DA NANG 2024 Q2', 'EXIF: 2024-05-20 • 4:3', 'JPEG', '2024:05:20 17:15:00', (960, 720))
make_img(os.path.join(b1, 'PXL_20240520.MP.jpg'), (236, 72, 153), 'LIVE PHOTO WIDE', '2024-05-20 • Motion Photo', 'JPEG', '2024:05:20 17:18:00', (1200, 675))
make_img(os.path.join(b1, '2024_Q4_WebP_Square.webp'), (16, 185, 129), 'SQUARE WEBP', '1:1 Modern WebP', 'WEBP', None, (720, 720))
make_img(os.path.join(b1, 'Sample_PNG_Portrait.png'), (99, 102, 241), 'PNG PORTRAIT', '9:16 Graphic', 'PNG', None, (540, 960))

# Batch 2: 1 ảnh mới + 1 ảnh trùng SHA-256 đổi tên + 3 file không hợp lệ để test Validate
make_img(os.path.join(b2, '2024_Q3_NewPhoto.jpg'), (234, 88, 12), '2024 Q3 WIDE', 'EXIF: 2024-08-10 • 16:9', 'JPEG', '2024:08:10 11:00:00', (1280, 720))
with open(img_q1, 'rb') as fsrc, open(os.path.join(b2, 'Renamed_Duplicate_HaNoi.jpg'), 'wb') as fdst:
    fdst.write(fsrc.read())
with open(os.path.join(b2, 'notes_invalid.txt'), 'w', encoding='utf-8') as f:
    f.write('File text nay phai bi bo qua khi validate')
open(os.path.join(b2, 'empty_zero_byte.jpg'), 'wb').close()
with open(os.path.join(b2, 'broken_archive.zip'), 'w') as f:
    f.write('not a valid zip')

# Batch 3: 2 gói ZIP Google Takeout tách ảnh (ZIP 1) và JSON + Album (ZIP 2)
tmp_dalat = os.path.join(base, '_tmp_dalat.jpg')
make_img(tmp_dalat, (219, 39, 119), 'GOOGLE TAKEOUT 2022', 'Photo in ZIP 1, JSON + Album in ZIP 2', 'JPEG', None, (1280, 720))
with zipfile.ZipFile(os.path.join(b3, 'takeout-001.zip'), 'w') as z1:
    z1.write(tmp_dalat, 'Takeout/Google Photos/Photos from 2022/IMG_DALAT_SUNSET.jpg')
os.remove(tmp_dalat)

meta = {
    'title': 'IMG_DALAT_SUNSET.jpg',
    'description': 'Hoang hon Da Lat (ghep tre tu ZIP 2)',
    'favorited': True,
    'photoTakenTime': {'timestamp': '1660559400'},
    'geoDataExif': {'latitude': 11.9404, 'longitude': 108.4583}
}
with zipfile.ZipFile(os.path.join(b3, 'takeout-002.zip'), 'w') as z2:
    z2.writestr('Takeout/Google Photos/Da Lat 2022/IMG_DALAT_SUNSET.jpg.supplemental-metadata.json', json.dumps(meta, indent=2))

print('SAMPLES_GENERATED_OK')
"@

python -c $pyScript
if ($LASTEXITCODE -ne 0) { throw "Tạo dữ liệu mẫu thất bại." }

# Tạo thêm 2 video MP4 mẫu + 1 cặp Apple Live Photo (JPG + MOV 2s) + 1 Android Motion Photo nhúng MP4 thật!
$ffmpeg = Join-Path $targetApp "tools\ffmpeg\ffmpeg.exe"
if (Test-Path $ffmpeg) {
    $mp4Wide = Join-Path $SampleDir "1_Batch_Photos_Video\Video_Landscape_16x9.mp4"
    & $ffmpeg -nostdin -loglevel error -y -f lavfi -i "testsrc=duration=2:size=640x360:rate=25" -metadata creation_time="2026-12-15T16:30:00Z" -pix_fmt yuv420p $mp4Wide
    $mp4Tall = Join-Path $SampleDir "1_Batch_Photos_Video\Video_Portrait_0m13s.mp4"
    & $ffmpeg -nostdin -loglevel error -y -f lavfi -i "testsrc2=duration=13:size=360x640:rate=20" -metadata creation_time="2026-12-12T14:10:00Z" -pix_fmt yuv420p $mp4Tall

    # Cặp Apple Live Photo thật: IMG_APPLE_LIVE.jpg + IMG_APPLE_LIVE.mov (2.5 giây)
    $appleLiveMov = Join-Path $SampleDir "1_Batch_Photos_Video\IMG_APPLE_LIVE.mov"
    & $ffmpeg -nostdin -loglevel error -y -f lavfi -i "smptebars=duration=2.5:size=480x640:rate=25" -metadata creation_time="2026-12-15T16:22:00Z" -pix_fmt yuv420p $appleLiveMov
    python -c @"
from PIL import Image, ImageDraw
img = Image.new('RGB', (480, 640), (124, 58, 237))
d = ImageDraw.Draw(img)
d.rectangle([20, 20, 460, 620], outline=(255,255,255), width=6)
d.text((50, 260), 'APPLE LIVE PHOTO', fill=(255,255,255))
d.text((50, 310), 'Paired with IMG_APPLE_LIVE.mov', fill=(230,240,255))
exif = img.getexif()
exif[36867] = '2026:12:15 16:22:00'
exif[306] = '2026:12:15 16:22:00'
exif[271] = 'Apple'
exif[272] = 'iPhone 16 Pro'
img.save(r'$SampleDir\1_Batch_Photos_Video\IMG_APPLE_LIVE.jpg', format='JPEG', exif=exif.tobytes())
"@

    # Android Motion Photo thật: ghép luồng MP4 2s vào ngay đuôi file PXL_20240520.MP.jpg
    $tmpMotionMp4 = Join-Path $SampleDir "_tmp_motion.mp4"
    & $ffmpeg -nostdin -loglevel error -y -f lavfi -i "testsrc=duration=2:size=640x360:rate=25" -pix_fmt yuv420p $tmpMotionMp4
    $targetMotionJpg = Join-Path $SampleDir "1_Batch_Photos_Video\PXL_20240520.MP.jpg"
    $jpgBytes = [System.IO.File]::ReadAllBytes($targetMotionJpg)
    $mp4Bytes = [System.IO.File]::ReadAllBytes($tmpMotionMp4)
    $combined = New-Object byte[] ($jpgBytes.Length + $mp4Bytes.Length)
    [Buffer]::BlockCopy($jpgBytes, 0, $combined, 0, $jpgBytes.Length)
    [Buffer]::BlockCopy($mp4Bytes, 0, $combined, $jpgBytes.Length, $mp4Bytes.Length)
    [System.IO.File]::WriteAllBytes($targetMotionJpg, $combined)
    Remove-Item $tmpMotionMp4 -Force

    Write-Output "Đã tạo 2 video MP4 mẫu + Apple Live Photo (JPG+MOV) + Android Motion Photo (nhúng MP4 thật)!"
}

Write-Output "=== [4/4] Mở sẵn LocalVault.exe và thư mục mẫu để bạn kéo thả test ngay ==="
Start-Process -FilePath (Join-Path $VaultTarget "LocalVault.exe") -WorkingDirectory $VaultTarget
Start-Process -FilePath "explorer.exe" -ArgumentList $SampleDir
Write-Output "READY_TO_TEST"
