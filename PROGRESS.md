# TIẾN ĐỘ DỰ ÁN — LOCALVAULT

*Cập nhật lần cuối: 2026-12-21 (`v0.5.0`)*

## Tổng quan giai đoạn

| Giai đoạn | Mô tả | Trạng thái |
| :--- | :--- | :--- |
| **Bước 0 (PoC)** | Khảo sát môi trường, App + Setup Deployer + Takeout Multi-ZIP + Duplicate + Crash Recovery | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 1** | Nền tảng (`v0.5.0`), bỏ `libvlc/win-x86 & win-arm64`, nâng cấp phiên bản an toàn, **đồng bộ `models/` tự động**, **LRU Thumbnail Cache + Async 100.000+ mục** | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 2** | Core Media Engine: HEIC/AVIF/WebP/RAW, LibVLC custom `Win32VideoHost`, Live Photo đầy đủ (Apple HEIC+MOV & Android Motion Photo), Zoom con lăn + Pan, Triple-click Full View | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 3a** | **Hàng đợi v2** (ZIP/RAR streaming, Pause/Cancel/Retry, bền vững `queue_state.json`, kiểm duyệt 2 lớp) + **Rolling Takeout Inbox Watcher (`takeout_inbox/`)** | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 3b** | **Existing Drive Scanner** (quét ổ cứng có sẵn, Dry-run Preview, bỏ qua thư mục hệ thống & kho, Copy mặc định / Move cùng ổ có `drive_move_journal.jsonl` + khôi phục an toàn khi crash) | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 4** | **Trùng lặp nâng cao** (2-stage `partial_hash` cho video lớn ≥ 16 MB + `dHash` 64-bit phát hiện ảnh tương tự + lọc & xác nhận hàng loạt) | 🟢 Hoàn thành & kiểm thử tự động (`32/32 PASS`) |
| **Giai đoạn 5** | Album ảo & Albums Locked CRUD + kéo thả spotlight, **Places offline (GeoNames v2 — 183k địa danh + 34 tỉnh/TP VN 2025)**, Export, **Quản lý dung lượng trực quan** (`%` Video/Ảnh/Live/Ứng dụng + SQLite `VACUUM`), **Bộ lọc kết hợp nâng cao** (Loại + Năm + Thiết bị + Địa điểm + Yêu thích) | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 6** | UI/UX kiểu Google Photos (Multi-select theo ngày/từng ảnh, thanh công cụ phẳng, hiệu ứng mờ + trượt FLIP mượt chỉ trên viewport, chuyển tab tức thì, `ModernMessageDialog`, `ImportReportDialog`, `MergePersonDialog`, `DriveScannerDialog`) | 🟢 Hoàn thành |
| **Giai đoạn 7** | **AI Local (ONNX Runtime DirectML/CPU + Tesseract 5 + SigLIP 2):** People (SCRFD + MobileFaceNet + gom nhóm + Đổi tên/Gộp/Ẩn), Pets (YOLOv8n), **Documents + OCR Việt–Anh (FTS5)**, **Tìm kiếm ngữ nghĩa song ngữ Việt–Anh (SigLIP 2 int8)** + tự quét nền nhường HDD | 🟢 Hoàn thành & kiểm thử tự động (`36/36 PASS`) |
| **Giai đoạn 8** | **Kiểm tra toàn vẹn SHA-256 (Bit-rot Check)** + **Sao lưu sang ổ đĩa thứ 2** / Benchmark tải lớn HDD 1 TB thực tế (500–700 GB) & kiểm thử đa máy Windows | 🟢 Bit-rot Check & Sao lưu ổ ngoài hoàn tất / ⬜ Benchmark HDD 1 TB & đa máy |

---

## Trạng thái kiểm thử (`v0.5.0`)

### 1. Đã triển khai & Kiểm thử tự động (`36/36 xUnit PASS`)
- [x] Đường dẫn tương đối 100%, đổi ký tự ổ đĩa không mất thư viện, phân chia `media/YYYY/Q1..Q4/`.
- [x] Giải mã `HEIC`, `AVIF`, `WebP`, `DNG`, video `MP4/MOV/MKV...` (FFmpeg/ffprobe + LibVLC) & Live Photo 2 chiều + Motion Photo MP4 nhúng.
- [x] Google Takeout Multi-ZIP Streaming & Ghép Metadata Trễ (Deferred Matching).
- [x] **Rolling Takeout Inbox Watcher (`TakeoutInboxWatcherService`):** bỏ qua `.crdownload`/`.part`/`.tmp`, kiểm tra ổn định 2 chu kỳ & khóa file trước khi tự xếp hàng đợi; tùy chọn `AutoDeleteVerifiedTakeoutZip` mặc định **TẮT**, chỉ xóa khi `FailedCount == 0`.
- [x] **Existing Drive Scanner (`DriveScannerService` + `DriveScannerDialog`):** quét xem trước (Dry-run Preview) theo thư mục, bỏ qua thư mục Windows/hệ thống/symlink/kho, ước tính trùng nhanh, chế độ Copy mặc định và **Move cùng phân vùng** có `logs/drive_move_journal.jsonl` + bảo vệ khôi phục ngược tệp gốc trong `StartupRecoveryService` (tệp trùng tuyệt đối không bị di chuyển/xóa).
- [x] **Trùng lặp nâng cao (`PerceptualHasher` + `Sha256Hasher.ComputePartialHashAsync` + `DuplicateManagerService`):** 2-stage hash cho tệp/video lớn ≥ 16 MB (không copy hàng GB ra staging khi trùng), `dHash` 64-bit quét phát hiện ảnh tương tự trong thư viện, bộ lọc `Tất cả / Trùng 100% / Ảnh tương tự` và xử lý hàng loạt (`ResolveBulkAsync`).
- [x] **Import Queue v2:** streaming `.zip` & `.rar` (SharpCompress), chống xếp trùng, Pause+Cancel không busy-spin, Retry, lưu bền vững `data/queue_state.json`, kiểm duyệt loại file 2 lớp.
- [x] **LRU Thumbnail Cache (`LruThumbnailCache` 600 thumbs)** + tải bất đồng bộ tối đa `100.000` mục + chuyển tab sidebar tức thì (`ClickMode="Press"`, mọi truy vấn & nạp ảnh chạy ở luồng nền).
- [x] **Locked Folder & Albums Locked:** cô lập hoàn toàn khỏi Thư viện, Album công khai, Tìm kiếm và Trùng lặp.
- [x] **AI Local People, Pets, Documents OCR & Tìm kiếm ngữ nghĩa Việt–Anh:** `det_500m.onnx`, `w600k_mbf.onnx`, `yolov8n.onnx`, Tesseract 5 (`vie`/`eng`) + SQLite FTS5, và **Google SigLIP 2 int8** (`vision_model_int8.onnx`, `text_model_int8.onnx`, `tokenizer.model` — SIMD `TensorPrimitives.Dot`, 0 MB VRAM).
- [x] **Places offline GeoNames v2** (`places.tsv.gz`, 3.10 MB, độ chính xác Quận/Huyện/Thành phố Việt Nam & quốc tế).
- [x] **Quản lý dung lượng & An toàn dài hạn (`VaultIntegrityService`):** biểu đồ phân bổ `%` Video / Ảnh / Live / Ứng dụng / Khác / Còn trống, sao lưu DB, **sao lưu sang ổ đĩa thứ 2**, **kiểm tra toàn vẹn SHA-256 chống bit-rot** (lưu log JSON), tối ưu `SQLite VACUUM`.
- [x] **Bộ lọc kết hợp nâng cao:** lọc chéo theo Loại media + Năm + Thiết bị chụp + Địa điểm + Yêu thích kết hợp thanh tìm kiếm.
- [x] **Setup Deployer (`LocalVault.Setup.exe`):** version gating, sao lưu DB trước khi nâng cấp, **tự đồng bộ `payload/models/` → `<VaultRoot>/models/`**.

### 2. Chưa kiểm thử (Cần kiểm thử thủ công trên phần cứng thực tế)
- [ ] Kiểm thử hiệu năng thực tế trên thư viện lớn (50.000–100.000 tệp / 500–700 GB) trên HDD rời 1 TB.
- [ ] Kiểm thử tính di động trên máy tính Windows thứ 2 chưa cài `.NET 10` và chưa có HEIF/HEVC extension.
- [ ] Kiểm thử file `.rar` thật nén bằng WinRAR (multi-part / RAR5 solid) trong Queue v2.

## v2.0.0 — Đồng bộ điện thoại

Đã build Windows x64 self-contained và Android debug. 73/73 bài .NET đạt. Đã chạy máy ảo Android 15 với máy chủ HTTPS và kho tạm riêng, kiểm tra truyền tiếp và mở lại. [Kịch bản, kết quả và giới hạn](PHONE_SYNC.md).
