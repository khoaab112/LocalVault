# LocalVault

Ứng dụng quản lý ảnh & video **100% offline** trên Windows (`.NET 10` + `WPF`), lưu toàn bộ dữ liệu trên một thư mục/ổ cứng độc lập, không cần cloud, không cài đặt vào hệ thống.

## Tính năng chính

- **Quản lý thư viện:** Dòng thời gian theo Năm/Quý (`media/YYYY/Q#/`), hỗ trợ `JPG/PNG/WebP/HEIC/AVIF/RAW`, video (`MP4/MOV/MKV...` phát qua LibVLC), **Live Photo** (Apple & Android) và mục **Kỷ niệm** (ảnh/video ngày này các năm trước).
- **Nhập dữ liệu an toàn:** Kéo thả tệp/thư mục, nhập trực tiếp **Google Takeout (`.zip`)** dạng streaming (không cần giải nén), hỗ trợ `.rar`, tự động theo dõi `takeout_inbox/`, kiểm tra định dạng/SHA-256 và **Quét ổ đĩa có sẵn** (Copy hoặc Move cùng ổ có nhật ký).
- **Chống trùng & Bảo vệ dữ liệu:** Kiểm tra SHA-256 (2 tầng cho video lớn), phát hiện ảnh tương tự (`dHash`), xử lý hàng loạt, khóa chỉ đọc (`Read-Only`), `Locked Folder`, **Kiểm tra toàn vẹn (Bit-rot Check)** và **Sao lưu & Khôi phục thông minh (`.zip`)** (toàn bộ kho hoặc theo khoảng tháng/năm/ngày tùy chỉnh; hỗ trợ gộp nhiều tệp `.zip` chống trùng SHA-256 và tự chữa lành tệp thiếu).
- **AI Local & Bản đồ:** Nhận diện **Người** (SCRFD + MobileFaceNet), **Thú cưng** (YOLOv8n), **Tài liệu & OCR Việt–Anh** (Tesseract 5 + FTS5), **Tìm kiếm ngữ nghĩa Việt–Anh** (SigLIP 2 int8), **Địa điểm offline** (GeoNames v2) kèm **Bản đồ OpenStreetMap** (tự lưu cache cục bộ), **Mini-Map trong bảng Info** và nút mở **Google Maps**.
- **Đồng bộ điện thoại (LocalVault Sync - Android 10+):** Sao lưu ảnh/video 1:1 qua **Wi-Fi (HTTPS + TLS pinning)** hoặc **USB**, tự động nối lại tệp lớn khi rớt mạng, tải bản gốc từ PC về album `Pictures/LocalVault/` và duyệt kho ảnh/video/Live Photo trên PC ngay từ điện thoại.
- **Tối ưu & Tự động dọn rác:** Nút **Tối ưu dữ liệu** (VACUUM cơ sở dữ liệu, giữ tối đa 2 bản sao lưu trước cập nhật và dọn tệp tạm/staging thừa); tự cập nhật qua **GitHub Releases** khi có mạng.

---

## 1. Hướng dẫn cài đặt & sử dụng nhanh

### Trên Windows (PC)
- **Yêu cầu:** Windows 10 / 11 (64-bit). Không cần cài thêm gì (đã đóng gói sẵn `.NET 10`, `LibVLC`, `FFmpeg/ffprobe` và mô hình AI).
- **Cài đặt & mở kho:**
  1. Giải nén gói **`LocalVault-Setup-vX.Y.Z`** *(giữ nguyên thư mục `payload/` cùng cấp với `LocalVault.Setup.exe`)*.
  2. Chạy **`LocalVault.Setup.exe`**, chọn ổ cứng/thư mục lưu kho (ví dụ `E:\LocalVault`) rồi bấm **Cài đặt** *(hoặc **Cập nhật** để nâng cấp mà vẫn giữ nguyên dữ liệu)*.
  3. Mở **`<Ổ_ĐĨA>\LocalVault\LocalVault.exe`** *(có thể cắm ổ cứng sang máy Windows khác chạy trực tiếp)*.
- **Nhập & quản lý:** Dùng nút **Tạo** để nhập thư mục/Google Takeout (`.zip`), hoặc kéo thả trực tiếp vào cửa sổ. Vào **Cài đặt → Tiện ích → Tối ưu dữ liệu** khi muốn nén cơ sở dữ liệu và dọn tệp tạm/staging thừa.

### Trên Android (`LocalVault Sync`)
- **Yêu cầu:** Android 10 (API 29) trở lên.
- **Cài đặt & ghép nối:**
  1. Cài tệp **`LocalVault-Sync-vX.Y.Z-debug.apk`** (hoặc bản release đã ký) lên điện thoại.
  2. **Kết nối Wi-Fi:** Đặt PC và điện thoại cùng mạng LAN → trên PC chọn **Đồng bộ điện thoại → Thêm thiết bị** → trên Android bấm **Quét QR** và xác nhận trên PC.
  3. **Kết nối USB:** Cắm cáp ở chế độ **Truyền tệp (MTP)**, trên Android bấm **Thiết lập USB** và cấp quyền thư mục `Download/LocalVault`.
  4. Cấp quyền đọc **toàn bộ ảnh, video và vị trí gốc** để giữ nguyên metadata.
- **Các tính năng chính trên điện thoại:**
  - **Sao lưu lên PC:** Mở tab **Thư mục** → chọn các thư mục cần sao lưu → bấm **Lưu và sao lưu**.
  - **Duyệt kho PC trên điện thoại:** Trên PC vào **Đồng bộ điện thoại → Kết nối → Cài đặt (⚙)** cạnh thiết bị để bật **Quyền xem thư viện** → mở tab **Lưu trữ** trên Android để xem ảnh/video/Live Photo và tải bản gốc về album `LocalVault`.
  - **Gửi tệp từ PC về điện thoại:** Bật **Cho phép nhận tệp từ PC này** trên Android → chọn ảnh/video trên PC → bấm **Tải về điện thoại**.

*(Xem hướng dẫn chi tiết về đồng bộ & khắc phục sự cố tại [PHONE_SYNC.md](PHONE_SYNC.md)).*

---

## 2. Yêu cầu để chạy & build dự án (Lập trình viên)

| Thành phần | Yêu cầu | Ghi chú |
| :--- | :--- | :--- |
| **OS** | Windows 10 / 11 (x64) | Bắt buộc cho WPF & DirectML |
| **.NET SDK** | `.NET 10.0 SDK` | Build `LocalVault.Core`, `App`, `Setup`, `Tests` |
| **Windows .NET Framework 4.8** | Có sẵn trên Windows 10/11 | Dùng `csc.exe` biên dịch `LocalVault.exe` launcher (~8 KB) |
| **FFmpeg & ffprobe** | Có trong `PATH` | Dùng đọc metadata & tạo thumbnail video (tự đóng gói khi publish) |
| **JDK 17** | `JAVA_HOME` | Chỉ cần khi build ứng dụng Android (`android/`) |
| **Android SDK 36** | `ANDROID_HOME` | Chỉ cần khi build APK (`minSdk 29`, `targetSdk 35`, `compileSdk 36`) |
| **Thư mục `models/`** *(tùy chọn)* | Đặt tại gốc repo | App vẫn chạy bình thường nếu chưa có model AI |

### Danh sách tệp trong thư mục `models/` (không đẩy lên Git)

```text
models/
├── faces/
│   ├── det_500m.onnx              # Nhận diện khuôn mặt (SCRFD)
│   └── w600k_mbf.onnx             # Trích xuất đặc trưng khuôn mặt (MobileFaceNet)
├── pets/
│   └── yolov8n.onnx               # Nhận diện thú cưng (Chó/Mèo/Chim/Ngựa)
├── ocr/
│   ├── vie.traineddata            # Tesseract 5 Tiếng Việt
│   └── eng.traineddata            # Tesseract 5 Tiếng Anh
├── geo/
│   └── places.tsv.gz              # Cơ sở dữ liệu địa danh offline (GeoNames v2)
└── semantic/
    ├── vision_model_int8.onnx     # Google SigLIP 2 Vision (int8)
    ├── text_model_int8.onnx       # Google SigLIP 2 Text (int8)
    └── tokenizer.model            # Gemma SentencePiece tokenizer
```

---

## 3. Cách build, test và đóng gói

Mở PowerShell tại thư mục gốc dự án:

```powershell
# 1. Build toàn bộ giải pháp
dotnet build LocalVault.slnx

# 2. Chạy bộ kiểm thử tự động (xUnit)
dotnet test LocalVault.slnx --no-build

# 3. Chạy trực tiếp bản Debug (chỉ định thư mục kho tùy ý)
dotnet run --project src\LocalVault.App\LocalVault.App.csproj -- --vault-root D:\LocalVault_Dev

# 4a. Build nhanh trên máy (không nén .zip -> chạy trực tiếp LocalVault.Setup.exe)
.\scripts\build-local.ps1

# 4b. Đóng gói 2 ZIP Windows và APK Android thử nghiệm
.\scripts\build-release-zip.ps1

# -SkipBuild dùng lại bản Windows từ 4a, vẫn chạy Gradle để cập nhật APK.
# -SkipAndroid chỉ đóng gói Windows.
```

### Build & cài APK Android riêng

```powershell
# 1. Build APK Debug (ký sẵn bằng khóa debug để cài thử trực tiếp)
.\android\gradlew.bat -p android assembleDebug
# File đầu ra: android\build\outputs\apk\debug\LocalVaultSync-debug.apk

# 2. Build APK Release (đã bật R8 minify + shrinkResources, cần ký keystore riêng trước khi phát hành)
.\android\gradlew.bat -p android assembleRelease
# File đầu ra: android\build\outputs\apk\release\LocalVaultSync-release-unsigned.apk

# 3. Cài đặt APK lên điện thoại qua ADB (đã bật USB Debugging)
adb install -r "android\build\outputs\apk\debug\LocalVaultSync-debug.apk"
```

Sau khi chạy, toàn bộ gói phát hành nằm trong `publish\release\`:
- `publish\release\LocalVault-Setup-v<version>\` — Thư mục bộ cài chạy trực tiếp ngay trên máy (`build-local.ps1`).
- `publish\release\LocalVault-Setup-v<version>.zip` — Gói bộ cài đầy đủ cho người dùng cài mới lần đầu (`build-release-zip.ps1`).
- `publish\release\LocalVault-v<version>-update.zip` — Gói cập nhật nhẹ cho tính năng tự cập nhật trong app qua **GitHub Releases** (`build-release-zip.ps1`).
- `publish\release\LocalVault-Sync-v<version>-debug.apk` — APK thử nghiệm cùng phiên bản với PC. Cần JDK 17 và Android SDK 36. APK dùng khóa debug, cần ký bằng khóa phát hành riêng trước khi phân phối chính thức.

---

## 4. Cách phát hành & cập nhật phiên bản mới

Chỉ `git push` code thì app **không** báo cập nhật — app kiểm tra phiên bản qua **GitHub Releases** (`khoaab112/LocalVault`, yêu cầu repo ở chế độ **Public**).

1. **Tăng phiên bản** trong [Directory.Build.props](Directory.Build.props) (ví dụ `0.5.0` → `0.6.0`).
2. **Đóng gói hai ZIP Windows và APK Android thử nghiệm**
   ```powershell
   .\scripts\build-release-zip.ps1
   ```
   Script sẽ tự tạo cả **`LocalVault-v0.6.0-update.zip`** (tự cập nhật trong app) và **`LocalVault-Setup-v0.6.0.zip`** (bộ cài đầy đủ cho người dùng mới, kèm FFmpeg/ffprobe & AI models).
3. **Tạo Release mới trên GitHub:**
   - Vào **Releases → Draft a new release**.
   - **Tag:** `v0.6.0` (đúng định dạng `vX.Y.Z`).
   - Đính kèm cả 2 file **`LocalVault-v0.6.0-update.zip`** và **`LocalVault-Setup-v0.6.0.zip`**, viết ngắn gọn ghi chú thay đổi rồi bấm **Publish release**.
4. **Phía người dùng:**
   - Mở app (khi có mạng) hoặc vào **Cài đặt → Kiểm tra cập nhật** → nút xanh **`↑ v0.6.0`** sẽ hiện ngay cạnh tên `LocalVault`.
   - Bấm vào để tải, kiểm tra `SHA-256`, tự sao lưu `vault.db`, thay thư mục `app/` an toàn và tự mở lại app (giữ nguyên 100% ảnh, video và dữ liệu).

*(Nếu muốn cập nhật trực tiếp bằng ổ đĩa/USB không cần mạng, chỉ cần chạy `LocalVault.Setup.exe` mới và chọn thư mục kho hiện tại.)*

---

## 5. Cấu trúc dự án

```text
LocalVault/
├── android/                    # Ứng dụng Android LocalVault Sync (Java, minSdk 29)
├── src/
│   ├── LocalVault.Core/        # Xử lý dữ liệu, SQLite, Import, Sync, AI Local, Duplicate, Integrity
│   ├── LocalVault.App/         # Giao diện WPF (.NET 10 + WPF-UI) & PhoneHost HTTPS/USB
│   ├── LocalVault.Wpd/         # Giao tiếp USB MTP (Windows Portable Devices)
│   ├── LocalVault.Setup/       # Trình cài đặt & nâng cấp lên ổ cứng
│   └── LocalVault.Launcher/    # File khởi chạy LocalVault.exe gọn nhẹ
├── tests/
│   └── LocalVault.Core.Tests/  # Kiểm thử tự động xUnit
├── scripts/
│   ├── build-local.ps1         # Build nhanh thư mục bộ cài chạy trực tiếp trên máy
│   └── build-release-zip.ps1   # Đóng gói ZIP Setup, ZIP Update và APK Android thử nghiệm
└── assets/                     # Logo & icon ứng dụng
```

Xem chi tiết kiến trúc tại [ARCHITECTURE.md](ARCHITECTURE.md) và hướng dẫn đồng bộ điện thoại tại [PHONE_SYNC.md](PHONE_SYNC.md).
