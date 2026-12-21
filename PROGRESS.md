# TIẾN ĐỘ DỰ ÁN — LOCALVAULT

*Cập nhật lần cuối: 2026-12-21 (`v0.3.1`)*

## Tổng quan giai đoạn

| Giai đoạn | Mô tả | Trạng thái |
| :--- | :--- | :--- |
| **Bước 0 (PoC)** | Khảo sát môi trường, Portable App + Setup Deployer + Takeout Multi-ZIP + Duplicate + Crash Recovery | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 1** | Nền tảng Portable (`v0.3.1`), bỏ `libvlc/win-x86 & win-arm64`, nâng cấp phiên bản an toàn, **đồng bộ `models/` tự động**, **LRU Thumbnail Cache + Async 100.000+ mục** | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 2** | Core Media Engine: HEIC/AVIF/WebP/RAW, LibVLC custom `Win32VideoHost`, Live Photo đầy đủ (Apple HEIC+MOV & Android Motion Photo), Zoom con lăn + Pan, Triple-click Full View | 🟢 Hoàn thành & kiểm thử tự động |
| **Giai đoạn 3** | **Hàng đợi v2** (ZIP/RAR streaming, Pause/Cancel/Retry, bền vững `queue_state.json`, kiểm duyệt 2 lớp) + **Rolling Takeout Inbox Watcher (`takeout_inbox/`)** | 🟢 Hoàn thành & kiểm thử tự động (`23/23 PASS`) |
| **Giai đoạn 3b** | **Existing Drive Scanner** (quét ổ cứng có sẵn, Dry-run Preview, Copy mặc định / Move cùng ổ có journal) | ⬜ Tiếp theo |
| **Giai đoạn 4** | Trùng lặp nâng cao (2-stage hash cho video lớn + pHash ảnh tương tự + xác nhận hàng loạt) | ⬜ Chưa bắt đầu |
| **Giai đoạn 5** | Album ảo CRUD + kéo thả spotlight, **Places offline (GeoNames v2 — 183k địa danh + 34 tỉnh/TP VN 2025)**, Export, Storage Management | 🟢 Album + Places hoàn tất / ⬜ Bộ lọc kết hợp nâng cao |
| **Giai đoạn 6** | UI/UX kiểu Google Photos (Multi-select theo ngày/từng ảnh, thanh công cụ phẳng, badge `+N` trên nút Làm mới, `ImportReportDialog`, `MergePersonDialog`) | 🟢 Hoàn thành |
| **Giai đoạn 7** | **AI Local (ONNX Runtime DirectML/CPU):** People (SCRFD + MobileFaceNet + gom nhóm + Đổi tên/Gộp/Ẩn) & Pets (YOLOv8n Chó/Mèo/Chim...) + **Chủ động tự quét nền nhường HDD** | 🟢 People & Pets hoàn tất / ⬜ Documents, Screenshots, OCR & Search Việt–Anh |
| **Giai đoạn 8** | Benchmark tải lớn trên HDD 1 TB thực tế (500–700 GB), Bit-rot check định kỳ, kiểm thử đa máy Windows | ⬜ Chưa bắt đầu |

---

## Trạng thái kiểm thử (`v0.3.1`)

### 1. Đã triển khai & Kiểm thử tự động (`23/23 xUnit PASS`)
- [x] Đường dẫn tương đối 100%, đổi ký tự ổ đĩa không mất thư viện, phân chia `media/YYYY/Q1..Q4/`.
- [x] Giải mã `HEIC`, `AVIF`, `WebP`, `DNG`, video `MP4/MOV/MKV...` (FFmpeg/ffprobe + LibVLC) & Live Photo 2 chiều + Motion Photo MP4 nhúng.
- [x] Google Takeout Multi-ZIP Streaming & Ghép Metadata Trễ (Deferred Matching).
- [x] **Rolling Takeout Inbox Watcher (`TakeoutInboxWatcherService`):** bỏ qua `.crdownload`/`.part`/`.tmp`, kiểm tra ổn định 2 chu kỳ & khóa file trước khi tự xếp hàng đợi; tùy chọn `AutoDeleteVerifiedTakeoutZip` mặc định **TẮT**, chỉ xóa khi `FailedCount == 0`.
- [x] **Import Queue v2:** streaming `.zip` & `.rar` (SharpCompress), chống xếp trùng, Pause+Cancel không busy-spin, Retry, lưu bền vững `data/queue_state.json`, kiểm duyệt loại file 2 lớp.
- [x] **LRU Thumbnail Cache (`LruThumbnailCache` 600 thumbs)** + tải bất đồng bộ tối đa `100.000` mục (`LoadMediaGrid` không còn giới hạn `2.000`), giải phóng thumbnail khi cuộn ra khỏi khung nhìn.
- [x] Trùng lặp tuyệt đối SHA-256 (không tự xóa), Trash an toàn (không tự xóa vĩnh viễn), khóa Read-Only tệp gốc trong `media/`.
- [x] **AI Local People & Pets** (`det_500m.onnx`, `w600k_mbf.onnx`, `yolov8n.onnx`) chạy thật qua DirectML/CPU + gom nhóm Cosine + sửa thủ công + tự quét chủ động nhường HDD.
- [x] **Places offline GeoNames v2** (`places.tsv.gz`, 3.10 MB, độ chính xác Quận/Huyện/Thành phố Việt Nam & quốc tế, tự nâng cấp qua `.geo_places_v2`).
- [x] **Portable Setup Deployer (`LocalVault.Setup.exe`):** version gating, sao lưu DB trước khi nâng cấp, **tự đồng bộ `payload/models/` → `<VaultRoot>/models/`**.

### 2. Chưa kiểm thử (Cần kiểm thử thủ công / giai đoạn sau)
- [ ] Quét Existing Drive Scanner (chưa xây dựng).
- [ ] Kiểm thử hiệu năng thực tế trên thư viện lớn (50.000–100.000 tệp / 500–700 GB) trên HDD rời 1 TB.
- [ ] Kiểm thử tính di động trên máy tính Windows thứ 2 chưa cài `.NET 10` và chưa có HEIF/HEVC extension.
- [ ] Kiểm thử file `.rar` thật nén bằng WinRAR (multi-part / RAR5 solid) trong Queue v2.
