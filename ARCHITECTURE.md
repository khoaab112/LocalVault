# KIẾN TRÚC HỆ THỐNG — LOCALVAULT

*Cập nhật lần cuối: 2026-12-21 (Bước 0 — Kiến trúc nền tảng & PoC)*

## 1. Khảo sát môi trường phát triển & Phản biện kỹ thuật (Rule 1)

### Môi trường thực tế
- **OS:** Windows 11 Pro 64-bit (`10.0.26300`)
- **CPU / RAM:** Intel Core i5-12400F (6C/12T), 32 GB RAM
- **GPU:** NVIDIA GeForce RTX 2060 SUPER *(giữ thiết kế hàng đợi AI tuần tự ≤ 4 GB VRAM + DirectML để đảm bảo chạy ổn định trên mọi máy đích)*
- **Toolchain đã có sẵn:** `.NET 10 SDK (10.0.404)`, `Git`, `FFmpeg & ffprobe 9.0.2-essentials`, `Python 3.12`.

### Phản biện kỹ thuật trước khi triển khai
1. **Giữ thư mục gốc HDD sạch mà không lỗi load native DLL:**
   - `.NET` self-contained sinh ~250–300 file DLL (`.NET runtime`, `e_sqlite3.dll`, `Magick.Native`, `libvlc.dll`, `onnxruntime.dll`). Nếu đặt thẳng ngoài `E:\LocalVault\` sẽ rất lộn xộn; nếu ép single-file sẽ xả DLL ra `%TEMP%` trên ổ C máy đích.
   - **Giải pháp:** Toàn bộ binary tự chứa nằm gọn trong `E:\LocalVault\app\LocalVault.App.exe`. Ngoài cùng `E:\LocalVault\LocalVault.exe` là một **launcher siêu nhẹ (~8 KB)** không cửa sổ console (target `.NET Framework 4.8` vốn tích hợp sẵn trong mọi máy Windows 10/11), chỉ làm nhiệm vụ khởi chạy `.\app\LocalVault.App.exe --vault-root "<thư mục chứa launcher>"`. Nhờ đó: 0 MB runtime thừa, 0 lỗi load native DLL, thư mục gốc cực gọn, và `LocalVault.Setup.exe` khi nâng cấp chỉ cần thay thư mục `app\`.
2. **SQLite trên ổ di động (NTFS/exFAT) & Rút ổ đột ngột:**
   - Trên ổ USB rời, WAL mode kết hợp `PRAGMA synchronous = FULL` + `PRAGMA foreign_keys = ON` + `PRAGMA busy_timeout = 5000` và `PRAGMA wal_checkpoint(TRUNCATE)` khi đóng app (và định kỳ sau mỗi đợt import) đảm bảo dữ liệu không bị kẹt trong file `-wal` khi rút ổ.
   - Thêm file khóa phiên `data/vault.lock` (giữ handle độc quyền trong suốt phiên chạy) để ngăn mở 2 cửa sổ ứng dụng vào cùng một kho.
3. **Tính nhất quán giữa DB và tệp vật lý khi import (Import Intent Journal):**
   - Mỗi tệp trong phiên import đi qua máy trạng thái rõ ràng trong bảng `import_items`:
     `PENDING → COPYING (.part trong staging/temp/) → VERIFIED (SHA-256) → MOVED_TO_VAULT (media/YYYY/Q#/) → COMMITTED`.
   - Khi khởi động lại sau sự cố mất điện/rút ổ, `StartupRecoveryService` rà soát:
     - Xóa tệp `.part` dở dang không còn phiên chạy.
     - Kiểm tra các bản ghi `MOVED_TO_VAULT` chưa `COMMITTED` để hoàn tất hoặc đối soát sạch sẽ.
     - Tránh tuyệt đối trạng thái "bản ghi ma" hoặc "tệp mồ côi".
4. **Đường dẫn tương đối 100%:**
   - Trong database SQLite, **tuyệt đối không lưu ký tự ổ đĩa** (`D:\`, `E:\`). Mọi đường dẫn media, thumbnail, staging đều lưu dạng tương đối theo chuẩn POSIX slash (`/`) tính từ `VaultRoot` (ví dụ `media/2024/Q2/20240512_143022_a1b2c3d4.jpg`, `thumbnails/a1/b2/a1b2c3d4...webp`).
   - Khi ổ đĩa đổi từ `D:` sang `E:` hay `G:`, `VaultPaths` tự tính lại đường dẫn vật lý từ `VaultRoot` tại runtime.
5. **Thumbnail tối ưu HDD cơ:**
   - Dùng cấu trúc **sharded folder 2 cấp** `thumbnails/<hash[0..2]>/<hash[2..4]>/<hash>.webp` (tối đa 256×256 thư mục con, mỗi thư mục chỉ vài ảnh) định dạng WebP chất lượng 80, cạnh dài 480px → đọc/ghi nhanh, tránh phân mảnh thư mục phẳng trên HDD cơ.
6. **Tách biệt `LocalVault.Setup.exe` & `LocalVault.exe`:**
   - `LocalVault.Setup.exe` là **Portable Deployer & Updater** chạy trên máy tính (không ghi Registry/Start Menu). Khi triển khai vào thư mục đã có `data/vault.db`, tự động sao lưu DB vào `backups/pre_upgrade_<timestamp>.db` rồi chỉ cập nhật `app/` và launcher `LocalVault.exe`, tuyệt đối không chạm vào `media/`, `data/`, `thumbnails/`, `staging/`, `models/`.
7. **Bảo vệ trải nghiệm cắm ổ cứng trực tiếp vào điện thoại Android (`.nomedia`):**
   - `VaultPaths.EnsureNoMediaMarkers()` (gọi tự động khi mở kho và khi `PortableDeployerService` triển khai/nâng cấp) tạo tệp rỗng `.nomedia` trong toàn bộ thư mục nội bộ (`app/`, `cache/`, `data/`, `thumbnails/`, `staging/`, `backups/`, `models/`, `logs/`, `takeout_inbox/`). Nhờ đó Android `MediaScanner` bỏ qua hoàn toàn icon VLC, mảnh bản đồ (`cache/map_tiles/`), thumbnail và tệp tạm; chỉ nhận diện ảnh/video thật trong `media/`. **Quy tắc bắt buộc cho các bản phát triển sau:** bất kỳ thư mục nội bộ/cache mới nào tạo thêm ở cấp `<VaultRoot>` đều phải được bổ sung vào danh sách `EnsureNoMediaMarkers()` và tuyệt đối không đặt `.nomedia` trong `media/`.

---

## 2. Cấu trúc thư mục Portable trên HDD

```text
<VaultRoot>/                     (Ví dụ: E:\LocalVault\)
 ├── LocalVault.exe              # Launcher siêu nhẹ (~8 KB), mở app\LocalVault.App.exe
 ├── app/                        # Toàn bộ bản self-contained .NET 10 win-x64
 │    ├── LocalVault.App.exe     # Ứng dụng WPF chính
 │    ├── *.dll                  # Runtime .NET 10, WPF-UI, SQLite, Magick.NET, LibVLC...
 │    └── tools/
 │         └── ffmpeg/           # ffmpeg.exe, ffprobe.exe (nhúng portable)
 ├── data/
 │    ├── vault.db               # Cơ sở dữ liệu SQLite chính
 │    ├── vault.lock             # File khóa chống mở 2 instance
 │    └── config.json            # Cấu hình ứng dụng (ngôn ngữ, theme, chính sách Trash...)
 ├── media/                      # Kho media quản lý theo Năm -> Quý
 │    ├── 2024/
 │    │    ├── Q1/               # Tháng 1–3
 │    │    ├── Q2/               # Tháng 4–6
 │    │    ├── Q3/               # Tháng 7–9
 │    │    └── Q4/               # Tháng 10–12
 │    └── UnknownDate/           # Media chưa xác định được ngày chụp
 ├── thumbnails/                 # Sharded 2 cấp: thumbnails/ab/cd/<sha256>.webp
 ├── staging/
 │    ├── duplicates/            # Ảnh trùng tương tự (khác SHA-256) từ nguồn tạm chờ xác nhận
 │    └── temp/                  # Tệp .part tạm khi đang copy/stream (tự dọn khi recovery)
 ├── backups/                    # Bản sao lưu tự động của vault.db
 ├── models/                     # Model AI Local (Giai đoạn 7) & GeoNames (Giai đoạn 5)
 ├── logs/                       # Nhật ký hoạt động & báo cáo đối soát import
 └── takeout_inbox/              # Thư mục chờ tải tùy chọn cho Rolling ZIP Import
```

---

## 3. Cấu trúc mã nguồn (.NET 10 Solution)

```text
LocalVault/
 ├── LocalVault.slnx
 ├── PROJECT_PROMPT.md
 ├── ARCHITECTURE.md
 ├── PROGRESS.md
 ├── HANDOFF.md
 ├── src/
 │    ├── LocalVault.Core/        # Class library (.NET 10): toàn bộ business logic & lưu trữ
 │    │    ├── Configuration/     # VaultConfig, VaultPaths, VaultLock
 │    │    ├── Data/              # SqliteConnectionFactory, SchemaMigrator, VaultRepository
 │    │    ├── Models/            # MediaItem, ImportJob, DuplicateCandidate, DeferredMetadata...
 │    │    ├── Media/             # Sha256Hasher, MediaInspector, ThumbnailService, FfmpegLocator
 │    │    ├── Import/            # MediaImportService, TakeoutZipImporter, DeferredTakeoutMatcher, StartupRecoveryService
 │    │    └── Deployment/        # PortableDeployerService (dùng chung cho Setup.exe và tests)
 │    ├── LocalVault.App/         # WPF (.NET 10 + WPF-UI): Giao diện chính Portable App
 │    ├── LocalVault.Setup/       # WPF (.NET 10 + WPF-UI): Portable Deployer & Updater
 │    └── LocalVault.Launcher/    # Launcher .NET Framework 4.8 (~8 KB) đặt ở gốc thư mục HDD
 └── tests/
      └── LocalVault.Core.Tests/  # xUnit: Unit & Integration tests
```

---

## 4. Lược đồ Database SQLite (Phiên bản nền tảng v1 — PoC & Giai đoạn 1)

- `schema_migrations`: quản lý phiên bản schema để nâng cấp an toàn.
- `media_items`:
  - `id`, `sha256` (indexed), `perceptual_hash`, `relative_path` (unique), `thumbnail_relative_path`
  - `original_file_name`, `media_type` (`image` / `video` / `live_photo`), `mime_type`, `extension`, `file_size`
  - `width`, `height`, `duration_ms`, `orientation`
  - `date_taken_utc`, `date_taken_source` (`takeout_json` / `exif` / `file_mtime` / `unknown`), `imported_at_utc`, `source_modified_at_utc`
  - `camera_make`, `camera_model`, `latitude`, `longitude`, `place_country`, `place_city`
  - `description`, `raw_takeout_json` (giữ nguyên văn JSON gốc từ Google Takeout)
  - `is_favorite`, `is_archived`, `trashed_at_utc`
- `albums` & `album_media`: album ảo (không nhân bản tệp vật lý).
- `import_jobs` & `import_items`: máy trạng thái nhập (`PENDING`, `COPYING`, `VERIFIED`, `MOVED_TO_VAULT`, `COMMITTED`, `DUPLICATE_PENDING`, `FAILED`) phục vụ Pause/Resume, Crash Recovery và Báo cáo đối soát.
- `duplicate_candidates` & `duplicate_decisions`: danh sách ảnh trùng chờ xác nhận (phân biệt `EXACT_SHA256` không cần bản sao vật lý vs `SIMILAR` lưu tạm trong `staging/duplicates/`) + lịch sử quyết định (không bao giờ tự xóa).
- `pending_takeout_metadata`: bảng chờ cho **Ghép Metadata Trễ (Deferred Metadata Matching)** xuyên nhiều gói ZIP Google Takeout.

---

## 5. Phạm vi Bước 0 (PoC) và tiêu chí nghiệm thu

| Tiêu chí PoC | Cách kiểm chứng |
| :--- | :--- |
| Chạy Portable self-contained trên thư mục độc lập | Publish `LocalVault.App` + `LocalVault.Setup` + `LocalVault.exe` launcher; mở app không cần cài runtime |
| Đường dẫn tương đối & đổi ký tự ổ đĩa | Copy/di chuyển toàn bộ thư mục Vault sang vị trí mới + test tự động đổi `VaultRoot` |
| Phân chia Năm/Quý tự động | Import ảnh nhiều ngày chụp → tự xếp vào `media/YYYY/Q1..Q4/` và `UnknownDate/` |
| Google Takeout 2-ZIP tách ảnh & JSON | Test tự động + test UI: ZIP #1 chứa ảnh, ZIP #2 chứa JSON + Album → tự ghép trễ, cập nhật ngày chụp, dời về đúng Năm/Quý, gắn album ảo, giữ nguyên JSON gốc |
| Xem ảnh (kể cả HEIC) & Video (MP4) | `Magick.NET` giải mã HEIC/JPG/PNG sang WebP thumbnail + viewer; `FFmpeg` trích thumbnail video + phát MP4 |
| Phát hiện trùng lặp & yêu cầu xác nhận | Import lại tệp trùng SHA-256 (kể cả đổi tên) → vào tab `Duplicates`, so sánh cũ/mới, giữ cũ / giữ cả hai / thay thế; tuyệt đối không tự xóa/ghi đè |
| Crash Recovery & Không sửa nguồn | Giả lập tệp `.part` dở dang + `MOVED_TO_VAULT` chưa commit → `StartupRecoveryService` phục hồi sạch; xác minh checksum thư mục nguồn không đổi |
| `LocalVault.Setup.exe` Deploy & Safe Upgrade | Triển khai mới sang thư mục đích + nâng cấp đè `app/` kiểm chứng tự backup `vault.db` và giữ nguyên 100% `media/` |

## LocalVault 2.0.0 — Sao lưu Android

`PhoneHost` trong WPF chạy Kestrel HTTPS và phản hồi truy vấn UDP trên cổng 48672 khi đã có thiết bị hoặc mở màn hình quản lý. Android native Java dùng MediaStore, ZXing, TLS ghim SHA-256 của chứng chỉ, thử địa chỉ đã lưu và broadcast tìm lại PC. Không cần dịch vụ Internet. QR dùng một lần, xác nhận trên PC. Khóa TLS được DPAPI bảo vệ theo người dùng Windows. Token ngẫu nhiên cấp riêng, PC lưu hash và xác thực lại mỗi yêu cầu. Chỉ có POST pair/config/compare/begin/chunk.

`PhoneStore` tạo bảng bổ sung trong vault.db cho thiết bị, nguồn, lịch sử, tệp đã xóa, nhật ký di chuyển, liên kết MP4 nhúng và hàng đợi thumbnail. Tệp tạm staging/phone được định danh bằng ID máy do PC cấp và SHA-256. Mỗi chunk được flush trước khi xác nhận. Sau khi kiểm tra toàn bộ, máy chủ tự sinh đường dẫn năm/quý, ghi nhật ký, di chuyển và tạo MediaItem. Bản nguồn chỉ được đánh dấu sau khi có bản vật lý đã xác minh. Truyền tiếp dựa vào độ dài tệp tạm. Luồng thumbnail riêng chạy tuần tự, AI dùng lịch quét hiện có.

Tham khảo [vận hành và kiểm thử](PHONE_SYNC.md).
