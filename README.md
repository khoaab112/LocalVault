# LocalVault

Ứng dụng quản lý ảnh & video **100% offline** trên Windows (`.NET 10` + `WPF`), lưu toàn bộ dữ liệu trên một thư mục/ổ cứng độc lập, không cần cloud, không cài đặt vào hệ thống.

## Tính năng chính

- **Quản lý thư viện:** Dòng thời gian theo Năm/Quý (`media/YYYY/Q#/`), hỗ trợ `JPG/PNG/WebP/HEIC/AVIF/RAW`, video (`MP4/MOV/MKV...` phát qua LibVLC) và **Live Photo** (Apple & Android).
- **Nhập dữ liệu an toàn:** Kéo thả tệp/thư mục, nhập trực tiếp **Google Takeout (`.zip`)** dạng streaming (không cần giải nén), hỗ trợ `.rar`, tự động theo dõi `takeout_inbox/`, và **Quét ổ đĩa có sẵn** (Copy hoặc Move cùng ổ có nhật ký).
- **Chống trùng & Bảo vệ dữ liệu:** Kiểm tra SHA-256 (2 tầng cho video lớn), phát hiện ảnh tương tự (`dHash`), xử lý hàng loạt, khóa chỉ đọc (`Read-Only`), `Locked Folder`, sao lưu ổ thứ 2, kiểm tra toàn vẹn (`Bit-rot Check`).
- **AI Local (Offline):** Nhận diện **Người** (SCRFD + MobileFaceNet), **Thú cưng** (YOLOv8n), **Tài liệu & OCR Việt–Anh** (Tesseract 5 + FTS5), **Địa điểm** (GeoNames v2), và **Tìm kiếm ngữ nghĩa Việt–Anh** (SigLIP 2 int8).

---

## 1. Yêu cầu để chạy ứng dụng (Người dùng cuối)

- **Hệ điều hành:** Windows 10 / 11 (64-bit).
- **Dung lượng chiếm dụng trên ổ đĩa:** **~916 MB** (gồm `app/` ~517 MB đã tích hợp `.NET 10`, `LibVLC`, `FFmpeg/ffprobe` và `models/` ~400 MB cho toàn bộ AI offline; nếu không dùng tìm kiếm ngữ nghĩa SigLIP 2 chỉ còn ~552 MB).
- **Không cần cài thêm gì** — chạy trực tiếp từ thư mục trên ổ cứng.
- **Cách chạy:**
  1. Chạy `LocalVault.Setup.exe` (trong `publish/release/`) để cài mới hoặc cập nhật ứng dụng lên ổ đĩa mong muốn (ví dụ `K:\LocalVault`).
  2. Mở **`<Ổ_ĐĨA>\LocalVault\LocalVault.exe`** để sử dụng.

---

## 2. Yêu cầu để chạy & build dự án (Lập trình viên)

| Thành phần | Yêu cầu | Ghi chú |
| :--- | :--- | :--- |
| **OS** | Windows 10 / 11 (x64) | Bắt buộc cho WPF & DirectML |
| **.NET SDK** | `.NET 10.0 SDK` | Build `LocalVault.Core`, `App`, `Setup`, `Tests` |
| **Windows .NET Framework 4.8** | Có sẵn trên Windows 10/11 | Dùng `csc.exe` biên dịch `LocalVault.exe` launcher (~8 KB) |
| **FFmpeg & ffprobe** | Có trong `PATH` | Dùng đọc metadata & tạo thumbnail video (tự đóng gói khi publish) |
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

# 2. Chạy bộ kiểm thử tự động (36/36 xUnit tests)
dotnet test LocalVault.slnx --no-build

# 3. Chạy trực tiếp bản Debug (chỉ định thư mục kho tùy ý)
dotnet run --project src\LocalVault.App\LocalVault.App.csproj -- --vault-root D:\LocalVault_Dev

# 4. Đóng gói bản phát hành đầy đủ (self-contained win-x64 -> publish\release\)
.\scripts\publish-portable.ps1
```

Sau bước 4, toàn bộ gói phát hành nằm trong `publish\release\`:
- `publish\release\LocalVault.Setup.exe` — Trình cài đặt / cập nhật an toàn (không làm mất ảnh & tự sao lưu DB).
- `publish\release\payload\` — Thư mục chạy trực tiếp gồm `LocalVault.exe`, `app/`, và `models/`.

---

## 4. Cấu trúc dự án

```text
LocalVault/
├── src/
│   ├── LocalVault.Core/        # Xử lý dữ liệu, SQLite, Import, AI Local, Duplicate, Integrity
│   ├── LocalVault.App/         # Giao diện WPF (.NET 10 + WPF-UI)
│   ├── LocalVault.Setup/       # Trình cài đặt & nâng cấp lên ổ cứng
│   └── LocalVault.Launcher/    # File khởi chạy LocalVault.exe gọn nhẹ
├── tests/
│   └── LocalVault.Core.Tests/  # Kiểm thử tự động xUnit
├── scripts/
│   └── publish-portable.ps1    # Script đóng gói phát hành win-x64
└── assets/                     # Logo & icon ứng dụng
```
