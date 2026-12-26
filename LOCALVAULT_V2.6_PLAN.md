# KẾ HOẠCH LOCALVAULT v2.6 — BẢN GHI NHẬN LỖI THỰC ĐỊA & NÂNG CẤP

*Cập nhật: 2026-12-26 (tổng hợp sau đợt kiểm thử thực tế trên kho chính thức `E:\` — 37.040 mục, `vault.db` 287 MB — và Xiaomi 14 Pro)*

---

## 1. Lỗi thực địa cần sửa ưu tiên (P0 / P1)

### 1.1. Điện thoại báo nháy "Mất kết nối" chu kỳ ~2 phút dù Wi-Fi bình thường
- **Hiện tượng:** Trong lúc sao lưu Wi-Fi (đặc biệt khi truyền video lớn 400–900 MB hoặc đối chiếu lô lớn), log `phone_events` ghi nhận kết nối lại đều đặn mỗi ~2 phút (`16:52:48 → 16:55:14 → 16:57:04`).
- **Nguyên nhân:** Kestrel trong `src/LocalVault.App/PhoneHost.cs` đang dùng mặc định `KeepAliveTimeout = 2 phút` và `MinRequestBodyDataRate = 240 B/s`. Khi kết nối keep-alive bị Kestrel đóng âm thầm, `HttpsURLConnection` trên Android dùng lại socket cũ gặp `EOFException` / `Connection reset`.
- **Hướng sửa:**
  - PC (`PhoneHost.cs`): Đặt `k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);` và `k.Limits.MinRequestBodyDataRate = null;`.
  - Android (`Lan.java`): Tự thử lại 1 lần âm thầm trên socket mới khi gặp `EOFException` / stale keep-alive trước khi báo mất kết nối lên UI.

### 1.2. Độ bền chạy nền khi tắt màn hình lâu trên Xiaomi HyperOS
- **Đã vá sơ bộ ở v2.5 (`b502c3f`):** Bổ sung `WifiManager.WifiLock` (`WIFI_MODE_FULL_LOW_LATENCY`) đi kèm `PARTIAL_WAKE_LOCK`.
- **Cần hoàn thiện ở v2.6:**
  - Đảm bảo `SyncService.loop()` không gọi `backgroundOff()` giữa chừng khi vẫn còn tệp chưa sao lưu xong trong các thư mục đã chọn (kể cả khi người dùng tắt màn hình và chưa bật công tắc "Chạy nền 24/7").
  - Thêm hướng dẫn / nút mở nhanh mục **Tiết kiệm pin → Không hạn chế** trên Xiaomi HyperOS.

---

## 2. Tính năng & Tối ưu hiệu năng đồng bộ (Yêu cầu mới cho v2.6)

### 2.1. Bảng chỉ mục `SHA-256` bền vững ngay trên app Android
- **Mục tiêu:** Khi cài và mở `LocalVault Sync` lần đầu, app tự lập và lưu bền vững bộ đệm `(mediaStoreId, size, dateModified) → sha256` (và `partial_hash`) trong SQLite cục bộ trên điện thoại.
- **Lợi ích:**
  - Dù kết nối qua **Wi-Fi hay USB**, hoặc kết nối sang **kho / ổ cứng dự phòng thứ 2**, điện thoại đã có sẵn hash — **không bao giờ phải hỏi lại hay tính lại từ đầu** cho các tệp không thay đổi.

### 2.2. Áp dụng `PartialHash` 2 tầng cho Phone Sync (`/compare`)
- **Mục tiêu:** Mở rộng cơ chế `PartialHash` (64 KB đầu + 64 KB giữa + 64 KB cuối + `fileSize`) hiện có trên PC sang cả luồng đối chiếu điện thoại với video/tệp lớn ≥ 16 MB.
- **Lợi ích:** Giảm thời gian đối chiếu lần đầu cho video 1–2 GB từ vài giây xuống **~5 ms**; chỉ tính full `SHA-256` khi `PartialHash` có khả năng khớp hoặc khi cần truyền tệp mới.

### 2.3. Nâng cấp USB (MTP) đối chiếu hash trước giống Wi-Fi
- **Mục tiêu:** Tận dụng bảng hash cục bộ trên Android, gửi tệp danh sách hash mã hóa qua hộp thư `Download/LocalVault/`. PC đối chiếu trước với `vault.db` và **chỉ kéo qua cáp MTP những tệp thực sự chưa có trong kho**.
- **Lợi ích:** Bỏ qua 100% ảnh/video trùng Google Photos qua USB nhanh ngang Wi-Fi, không phải kéo hàng chục GB ảnh cũ qua cáp MTP và giảm ghi đĩa cho HDD cơ.

### 2.4. Tự nhận diện phần cứng ổ lưu trữ (SSD vs HDD) & hồ sơ thiết bị từ lần đầu
- **Mục tiêu:** Mở rộng cơ chế kiểm tra `IOCTL_STORAGE_QUERY_PROPERTY` sẵn có để gắn hồ sơ hiệu năng ngay khi mở kho/thiết bị lần đầu:
  - **Trên HDD cơ:** Giữ chế độ tuần tự, nhường đĩa êm ái.
  - **Trên SSD rời:** Mở khóa song song hóa ghi tệp, tạo thumbnail và quét AI để tận dụng tối đa băng thông SSD.

---

## 3. Hạng mục kỹ thuật & bảo mật từ đợt Audit cần hoàn tất ở v2.6

- **`LV-007` — Ký phát hành Android Release Keystore:** Chuyển APK phân phối chính thức sang khóa phát hành riêng (`debuggable=false`, quản lý keystore an toàn để không gãy nâng cấp).
- **`LV-013` — Tối ưu RAM cho AI Semantic & Face Clustering:** Tránh nạp toàn bộ vector vào RAM khi thư viện vượt mốc 100.000–200.000 ảnh (kho `E:\` hiện đã có 37.040 mục).
- **`LV-018` / `LV-020` — Hiệu năng đồng thời & WPD COM:** Tháo khóa toàn cục `PhoneHost.gate` cho các tác vụ không xung đột và dọn triệt để COM RCW trong `LocalVault.Wpd`.
- **`LV-035` — Tách nhỏ `MainWindow.xaml.cs` (~12.2k dòng):** Tiếp tục tách các màn hình độc lập (Viewer, InfoPanel, Duplicates, Storage, Settings) sang `partial class` / `UserControl`.

---

## 4. Ghi chú các bản vá đã hoàn thành
- **Cuối đợt v2.5 (`origin/v2.5`):**
  - `4abe3d9`: Sửa crash native `0xc0000005` trong `OnnxSessionFactory.Create`, đẩy sao lưu DB của `LocalVault.Setup.exe` ra luồng nền (hết `(Not Responding)`), và sửa dòng đỏ giả `USB · Hãy mở LocalVault Sync để nhận cấu hình.`.
  - `b502c3f`: Bổ sung `WifiLock` (`WIFI_MODE_FULL_LOW_LATENCY`) trên Android `SyncService`.
- **Đã hoàn thành trên nhánh `v2.6`:**
  - `ad77dd1`: Nâng `KeepAliveTimeout = 10 phút` + bỏ `MinRequestBodyDataRate` (`PhoneHost.cs`), thêm retry socket keep-alive cũ (`Lan.java`), thêm `HashIndexStore` lưu `SHA-256` bền vững trên Android và `hasPendingBackup` giữ nền.
  - Sửa vòng lặp spam `Đang đối chiếu` → `Không có sự thay đổi` mỗi 12 giây sau khi rảnh (đồng bộ `revision` khi `uploaded == 0 && errors == 0`) và đổi hiển thị tốc độ sang cửa sổ tức thời ~3,5 giây (`SyncService.java`).
