# TIẾN ĐỘ DỰ ÁN — LOCALVAULT

*Cập nhật lần cuối: 2026-12-21*

## Tổng quan giai đoạn

| Giai đoạn | Mô tả | Trạng thái |
| :--- | :--- | :--- |
| **Bước 0 (PoC)** | Khảo sát môi trường, kiến trúc, PoC Portable App + Setup Deployer + Takeout Multi-ZIP + Duplicate + Crash Recovery | 🟢 Hoàn thành triển khai & kiểm thử tự động (chờ kiểm thử thủ công trên HDD 1 TB) |
| **Giai đoạn 1** | Hoàn thiện nền tảng Portable, tối ưu kích thước publish, backup định kỳ tự động | ⬜ Tiếp theo |
| **Giai đoạn 2** | Core Media Engine: HEIC/AVIF/WebP/RAW, LibVLC, **Live Photo đầy đủ (Apple HEIC+MOV 2 chiều + Android Motion Photo MP4 nhúng + phát trong Lightbox)** | 🟢 Đã triển khai & kiểm thử tự động (`v0.2.0`, 15/15 PASS) |
| **Giai đoạn 3** | Google Takeout Rolling Inbox Watch Mode (auto-watch `.zip` tải xong) + Existing Drive Scanner (dry-run, Copy/Move) + Pause/Resume UI | ⬜ Chưa bắt đầu |
| **Giai đoạn 4** | Trùng lặp nâng cao (2-stage hash cho video lớn + pHash ảnh tương tự + xác nhận hàng loạt) | ⬜ Chưa bắt đầu |
| **Giai đoạn 5** | Album ảo CRUD đầy đủ, bộ lọc kết hợp, Places (GeoNames offline), Export, Storage Management chi tiết | ⬜ Chưa bắt đầu |
| **Giai đoạn 6** | Hoàn thiện UI/UX (timeline scrubber năm/tháng, chọn nhiều ảnh hàng loạt, tối ưu đa DPI) | ⬜ Chưa bắt đầu |
| **Giai đoạn 7** | AI Local (ONNX Runtime + DirectML/CPU, hàng đợi ≤ 4 GB VRAM, đọc thumbnail 1–2 luồng): People, Pets, Screenshots, Documents, OCR & Search Việt–Anh | ⬜ Chưa bắt đầu |
| **Giai đoạn 8** | Benchmark tải lớn trên HDD 1 TB thực tế, Bit-rot check, kiểm thử đa máy Windows | ⬜ Chưa bắt đầu |

---

## Chi tiết phân loại trạng thái (Bước 0 — PoC)

### 1. Đã triển khai & Đã kiểm thử tự động (9/9 xUnit PASS — 2.32s)
- [x] Đường dẫn tương đối 100% (`VaultPaths`) và khả năng di chuyển toàn bộ kho sang thư mục gốc mới (mô phỏng đổi ký tự ổ đĩa).
- [x] Phân chia thư mục vật lý tự động theo Năm → Quý (`media/YYYY/Q1..Q4/` và `media/UnknownDate/`).
- [x] Xác minh `Magick.NET` hỗ trợ đọc độc lập codec Windows cho `HEIC`, `AVIF`, `WebP`, `DNG` + tạo thumbnail WebP sharded 2 cấp (`thumbnails/ab/cd/<sha256>.webp`).
- [x] Xác minh đường ống video `MP4` thật qua `ffprobe` (đọc width/height/duration) + `ffmpeg` (trích xuất frame tạo thumbnail WebP).
- [x] **Google Takeout Multi-ZIP Streaming & Ghép Metadata Trễ (Deferred Matching):** nhập riêng `takeout-001.zip` (chỉ ảnh), xóa ZIP #1, nhập tiếp `takeout-002.zip` (chỉ JSON + Album) → tự ghép trễ, cập nhật ngày chụp, dời tệp về đúng `media/2022/Q3/`, giữ nguyên JSON gốc, gắn vào album ảo.
- [x] Phát hiện trùng lặp tuyệt đối SHA-256 (kể cả đổi tên), đưa vào `duplicate_candidates` chờ xác nhận, giữ lịch sử quyết định (`duplicate_decisions`), tuyệt đối không tự xóa/ghi đè.
- [x] Bảo vệ tệp nguồn (kiểm tra checksum nguồn không thay đổi trước & sau import).
- [x] **Crash Recovery (`StartupRecoveryService`):** dọn tệp `.part` dở dang, dọn tệp mồ côi `MovedToVault` chưa commit, đánh dấu job đang chạy sang `paused`.
- [x] **Trash 30 ngày (`TrashCleanupService`):** chỉ xóa vĩnh viễn tệp vật lý + DB của các mục quá hạn 30 ngày, giữ nguyên mục chưa quá hạn.
- [x] **Single-Instance Lock (`VaultLock`):** chặn mở 2 phiên ứng dụng cùng lúc vào chung 1 kho.
- [x] **Portable Deployer & Safe Upgrade (`PortableDeployerService`):** triển khai mới và nâng cấp đè `app/` kèm tự động sao lưu `vault.db`, giữ nguyên 100% `media/`.

### 2. Đã triển khai & Đã đóng gói Portable thực tế (`scripts/publish-portable.ps1`)
- [x] `publish/release/LocalVault.Setup.exe` (`167.5 MB` — chạy trên máy tính khi triển khai/nâng cấp, không chép vào HDD).
- [x] `publish/release/payload/LocalVault.exe` (`5 KB` — launcher nhẹ đặt ngoài gốc HDD).
- [x] `publish/release/payload/app/` (`676.3 MB` — self-contained `.NET 10 win-x64` + `WPF-UI` + `SQLite` + `Magick.NET` + `LibVLC` + `FFmpeg/ffprobe 9.0.2`).
- [x] Giao diện WPF thật (`LocalVault.App` & `LocalVault.Setup`): Dark/Light Mode, song ngữ VI/EN, lưới ảnh virtualized, Lightbox xem ảnh + phát video LibVLC, duyệt ảnh trùng cạnh nhau, sao lưu DB, dọn Trash có thông báo & thanh tiến trình.

### 3. Chưa kiểm thử (Cần thực hiện ở bước tiếp theo)
- [ ] Kiểm thử giao diện tương tác thủ công bằng mắt thật (mở `LocalVault.Setup.exe`, triển khai lên ổ HDD 1 TB khi cắm ổ, mở `LocalVault.exe` kiểm tra trải nghiệm UI, xem ảnh HEIC thật & phát video MP4/MOV thực tế).
- [ ] Kiểm thử trên máy tính Windows thứ 2 chưa cài `.NET 10` và chưa cài HEIF/HEVC extension.
- [ ] Tối ưu loại bỏ thư mục `libvlc/win-x86` thừa (nếu có trong gói `VideoLAN.LibVLC.Windows`) để giảm thêm ~100 MB dung lượng `app/`.
