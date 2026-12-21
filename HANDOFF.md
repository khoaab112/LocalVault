# TÀI LIỆU BÀN GIAO — LOCALVAULT (HANDOFF)

*Cập nhật lần cuối: 2026-12-21 (`v0.3.1`)*

## 1. Trạng thái hiện tại
Phiên bản **`v0.3.1`** đã triển khai & pass **`23/23` unit test** (bao gồm test chạy thật 3 model ONNX qua DirectML/CPU, GeoNames v2 offline, Queue v2, Takeout Inbox Watcher).

- **Build & Test nhanh:**
  ```powershell
  dotnet build LocalVault.slnx -c Debug --no-restore
  dotnet test tests/LocalVault.Core.Tests/LocalVault.Core.Tests.csproj -c Debug --no-restore
  ```
- **Đóng gói Portable (`Setup.exe` + `LocalVault.exe` + `app/` + `models/` + FFmpeg):**
  ```powershell
  .\scripts\publish-portable.ps1
  ```
  Kết quả tại `publish/release/`:
  - `publish/release/LocalVault.Setup.exe` — Triển khai mới / nâng cấp có kiểm soát phiên bản (tự sao lưu DB & tự đồng bộ `payload/models/`).
  - `publish/release/payload/LocalVault.exe` (~8 KB launcher `net48`).
  - `publish/release/payload/app/` (self-contained `.NET 10 win-x64`, đã bỏ `libvlc/win-x86` & `win-arm64`).
  - `publish/release/payload/models/` (`det_500m.onnx`, `w600k_mbf.onnx`, `yolov8n.onnx`, `places.tsv.gz` — ~30.7 MB tổng cộng).

## 2. Kiến trúc & Điểm kỹ thuật quan trọng cần lưu ý
1. **SQLite WAL đồng thời (`SqliteConnectionFactory.cs`):** Dùng `Cache = Default` + khởi tạo `WAL` 1 lần duy nhất + `synchronous = NORMAL` + `busy_timeout = 15000` (không dùng `Shared` vì khóa chéo luồng UI khi import).
2. **WPF Airspace & FluentWindow (`MainWindow.xaml`):** `ViewerOverlay` ở `Grid.Row="1" Grid.RowSpan="2"`, video chạy trong `Win32VideoHost` (không dùng `LibVLCSharp.WPF.VideoView`), thanh top toolbar khóa cứng `Height="46"` tránh giật khung hình khi chọn ảnh, `ProgressBar` trong `DataTemplate` phải đặt `Mode=OneWay`.
3. **LRU Cache & Async Timeline:** `LruThumbnailCache` (600 thumbs) + `LoadMediaGrid` tải bất đồng bộ tối đa `100.000` mục + hủy/giải phóng thumbnail qua cờ thread-safe `TimelineTileViewModel.IsInViewport`.
4. **Takeout Inbox Watcher (`TakeoutInboxWatcherService.cs`):** Polling 3 giây (ổn định hơn `FileSystemWatcher` trên USB/exFAT), kiểm tra kích thước qua 2 chu kỳ + khóa file + đọc được ZIP trước khi xếp vào `ImportQueueService`.
5. **AI Local (`src/LocalVault.Core/AI/`):** Nạp tuần tự từng model (Pets → giải phóng VRAM → People) để không tràn 4 GB VRAM; tự tạm dừng nhường HDD khi có đợt import mới; không bao giờ ghi đè chỉnh sửa thủ công.
6. **An toàn dữ liệu:** Không tự xóa Trash hay tệp trùng; tệp gốc `media/` bật `ReadOnly`; tuyệt đối không lưu ký tự ổ đĩa vào SQLite.

## 3. Việc ưu tiên tiếp theo
1. **Existing Drive Scanner:** Quét ảnh/video có sẵn trên HDD/ổ rời (bỏ qua thư mục Windows & thư mục kho LocalVault), màn Dry-run Preview, cho chọn thư mục, Copy (mặc định) hoặc Move nội bộ cùng ổ (opt-in có journal).
2. **Trùng lặp nâng cao:** 2-stage hash cho video lớn + perceptual hash (`pHash`/`dHash`) phát hiện ảnh tương tự + xác nhận hàng loạt.
3. **AI giai đoạn sau:** Nhận diện **Documents** & **Screenshots** chính xác hơn, **OCR tiếng Việt + Anh** (SQLite FTS5), và **tìm kiếm ngữ nghĩa song ngữ** (Multilingual CLIP/SigLIP).
4. **Kiểm thử thư viện lớn & đa máy:** Benchmark 50k–100k ảnh (500–700 GB) trên HDD 1 TB + test máy Windows thứ 2 sạch.

## 4. Quy tắc bắt buộc
- Luôn tuân thủ **Rule 1 (Tư duy phản biện)** và **Rule 2 (Trung thực trạng thái kiểm thử)** trong [PROJECT_PROMPT.md](file:///d:/coding/LocalVault/PROJECT_PROMPT.md).
- Không đẩy dữ liệu cá nhân, `models/` (nhị phân lớn), `publish/`, `bin/`, `obj/` lên GitHub.
