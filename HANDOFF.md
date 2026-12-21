# TÀI LIỆU BÀN GIAO — LOCALVAULT (HANDOFF)

*Cập nhật lần cuối: 2026-12-21*

## 1. Trạng thái hiện tại
**Bước 0 (PoC) đã hoàn tất xây dựng, kiểm thử tự động (9/9 PASS) và đóng gói Portable thành công.**

- **Build & Test nhanh:**
  ```powershell
  dotnet build LocalVault.slnx -c Debug
  dotnet test tests/LocalVault.Core.Tests/LocalVault.Core.Tests.csproj -c Debug
  ```
- **Đóng gói Portable (`Setup.exe` + `LocalVault.exe` + `app/` + FFmpeg):**
  ```powershell
  .\scripts\publish-portable.ps1
  ```
  Kết quả nằm tại `publish/release/`:
  - `publish/release/LocalVault.Setup.exe` — Mở để chọn ổ HDD triển khai mới hoặc nâng cấp an toàn.
  - `publish/release/payload/LocalVault.exe` (5 KB) & `publish/release/payload/app/` (676.3 MB).

## 2. Những điểm kỹ thuật quan trọng đã xử lý trong Bước 0
1. **Deadlock pipe `ffmpeg`/`ffprobe`:** Đã sửa triệt để bằng `-nostdin -loglevel error` và đọc bất đồng bộ đồng thời `StandardOutput` + `StandardError` trước `WaitForExitAsync`.
2. **`Magick.NET` & HEIC:** `Magick.NET-Q8-AnyCPU` hỗ trợ **đọc (decode)** HEIC/AVIF/WebP/DNG (không hỗ trợ encode HEIC do bằng sáng chế HEVC — đúng với nhu cầu chỉ đọc của app).
3. **Kiến trúc Launcher 5 KB (`src/LocalVault.Launcher/Program.cs`):** Build target `.NET Framework 4.8` qua `csc.exe` có sẵn trên Windows 10/11 để giữ thư mục gốc HDD cực gọn mà toàn bộ ~300 native DLL nằm sạch trong `app/`.

## 3. Việc ưu tiên làm tiếp theo (Sau khi người dùng test thử PoC)
1. Người dùng chạy thử `publish/release/LocalVault.Setup.exe` triển khai ra một thư mục thử nghiệm (hoặc ổ HDD 1 TB khi cắm vào) với **dữ liệu mẫu nhỏ** (tuyệt đối chưa dùng 500 GB thật) để đánh giá UX thực tế.
2. Tinh gọn `publish-portable.ps1` (loại bỏ `libvlc/win-x86` thừa nếu tồn tại để giảm ~100 MB dung lượng `app/`).
3. Triển khai **Giai đoạn 3 (ưu tiên thực tế cho 500 GB Google Photos)**:
   - **Rolling Takeout Inbox Watcher (`takeout_inbox/`)**: tự chờ file `.zip` tải xong hoàn toàn (bỏ qua `.crdownload`/`.part`), streaming import + verify SHA-256 + nút/tùy chọn xóa ZIP đã xác minh 100%.
   - **Existing Drive Scanner**: quét ảnh/video có sẵn trên ổ đĩa, màn hình Dry-run Preview, chọn thư mục, Copy (mặc định) / Move nội bộ cùng ổ (opt-in kèm log).
   - **Pause / Resume** phiên import ngay trên UI.

## 4. Quy tắc bắt buộc cho mọi Coding Agent tiếp quản
- Luôn tuân thủ **Rule 1 (Tư duy phản biện)** trong [PROJECT_PROMPT.md](file:///d:/coding/LocalVault/PROJECT_PROMPT.md).
- Không tự ý xóa/ghi đè ảnh trùng chưa xác nhận; không lưu ký tự ổ đĩa vào SQLite; không test bằng 500 GB thật khi bộ test giả lập chưa đạt 100%.
