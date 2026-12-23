# TÀI LIỆU BÀN GIAO — LOCALVAULT (HANDOFF)

*Cập nhật lần cuối: 2026-12-21 (`v0.5.0`)*

## 1. Trạng thái hiện tại
Phiên bản **`v0.5.0`** đã triển khai & pass **`36/36` unit test** (bao gồm AI Local People/Pets ONNX + Documents OCR Tesseract 5 FTS5 + **Tìm kiếm ngữ nghĩa Việt–Anh SigLIP 2 int8**, GeoNames v2 offline, Queue v2, Takeout Inbox Watcher, Locked Folder/Albums Locked, Existing Drive Scanner + Safe Same-Volume Move, Trùng lặp nâng cao 2-stage/dHash/bulk, Bộ lọc kết hợp nâng cao, và Kiểm tra toàn vẹn SHA-256 + Sao lưu ổ đĩa thứ 2).

- **Build & Test nhanh:**
  ```powershell
  dotnet build LocalVault.slnx -c Debug --no-restore
  dotnet test tests/LocalVault.Core.Tests/LocalVault.Core.Tests.csproj -c Debug --no-restore
  ```
- **Đóng gói phát hành (`Setup.exe` + `LocalVault.exe` + `app/` + `models/` + FFmpeg):**
  ```powershell
  .\scripts\publish-portable.ps1
  ```
  Kết quả tại `publish/release/`:
  - `publish/release/LocalVault.Setup.exe` — Triển khai mới / nâng cấp có kiểm soát phiên bản (tự sao lưu DB & tự đồng bộ `payload/models/`).
  - `publish/release/payload/LocalVault.exe` (~8 KB launcher `net48`).
  - `publish/release/payload/app/` (self-contained `.NET 10 win-x64`, đã bỏ `libvlc/win-x86` & `win-arm64`).
  - `publish/release/payload/models/` (`det_500m.onnx`, `w600k_mbf.onnx`, `yolov8n.onnx`, `ocr/vie+eng.traineddata`, `semantic/vision_model_int8.onnx + text_model_int8.onnx + tokenizer.model`, `places.tsv.gz`).

## 2. Kiến trúc & Điểm kỹ thuật quan trọng cần lưu ý
1. **SQLite WAL đồng thời (`SqliteConnectionFactory.cs`):** Dùng `Cache = Default` + khởi tạo `WAL` 1 lần duy nhất + `synchronous = NORMAL` + `busy_timeout = 15000` (không dùng `Shared` vì khóa chéo luồng UI khi import).
2. **WPF Airspace & FluentWindow (`MainWindow.xaml`):** `ViewerOverlay` ở `Grid.Row="1" Grid.RowSpan="2"`, video chạy trong `Win32VideoHost`, thanh top toolbar khóa cứng `Height="46"`, sidebar dùng `ClickMode="Press"` + tải dữ liệu/ảnh hoàn toàn bất đồng bộ với `_navVersion`.
3. **LRU Cache & Async Timeline:** `LruThumbnailCache` (600 thumbs) + `LoadMediaGrid` tải bất đồng bộ tối đa `100.000` mục + hủy/giải phóng thumbnail qua cờ thread-safe `TimelineTileViewModel.IsInViewport`.
4. **Existing Drive Scanner & Safe Same-Volume Move (`DriveScannerService.cs`, `VaultImportService.cs`, `StartupRecoveryService.cs`):** Bỏ qua thư mục hệ thống Windows/symlink/kho, ước tính trùng nhanh, Move cùng phân vùng ghi `logs/drive_move_journal.jsonl` + cờ `SameVolumeMoveMarker` để `StartupRecoveryService` khôi phục ngược tệp gốc thay vì xóa nếu mất điện trước khi commit DB; tệp trùng SHA-256 luôn được giữ nguyên ở nguồn.
5. **Takeout Inbox Watcher (`TakeoutInboxWatcherService.cs`):** Polling 3 giây, kiểm tra kích thước qua 2 chu kỳ + khóa file + đọc được ZIP trước khi xếp vào `ImportQueueService`.
6. **AI Local (`src/LocalVault.Core/AI/`):** Nạp tuần tự từng model (Pets → People → OCR Documents) để không tràn 4 GB VRAM; tự tạm dừng nhường HDD khi có đợt import mới; không bao giờ ghi đè chỉnh sửa thủ công.
7. **An toàn dữ liệu:** Không tự xóa Trash hay tệp trùng; tệp gốc `media/` bật `ReadOnly`; tuyệt đối không lưu ký tự ổ đĩa vào SQLite.

## 3. Việc ưu tiên tiếp theo
1. **Benchmark tải lớn & Đa máy Windows (Kiểm thử thực địa):** Đo hiệu năng thực tế 50k–100k ảnh (500–700 GB) trên HDD rời 1 TB + test trên máy Windows thứ 2 sạch (chưa cài `.NET 10` / codec HEIF/HEVC) + test file `.rar` WinRAR thực tế.

## 4. Quy tắc bắt buộc
- Luôn tuân thủ **Rule 1 (Tư duy phản biện)** và **Rule 2 (Trung thực trạng thái kiểm thử)** trong [PROJECT_PROMPT.md](file:///d:/coding/LocalVault/PROJECT_PROMPT.md).
- Không đẩy dữ liệu cá nhân, `models/` (nhị phân lớn), `publish/`, `bin/`, `obj/` lên GitHub.

## v2.0.0

Xem [PHONE_SYNC.md](PHONE_SYNC.md) trước khi thử ghép nối. Điểm vào là MainWindow.Phone.cs, PhoneHost.cs, PhoneStore.cs và android/src/main/java/vault/sync. Cần thử camera thật, đổi IP, hộp thoại WPF, phục hồi khi tháo ổ USB, ký phát hành Android và kiểm thử trên HDD. Chưa cập nhật kho thật hoặc đăng bản phát hành.
