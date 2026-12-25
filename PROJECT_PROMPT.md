# DỰ ÁN LOCALVAULT (QUẢN LÝ ẢNH & VIDEO OFFLINE PORTABLE)

## 1. Bối cảnh và mục tiêu

Xây dựng ứng dụng Windows quản lý ảnh, video và dữ liệu cá nhân, mang lại trải nghiệm sử dụng gần giống Google Photos nhất có thể với giao diện hiện đại riêng.

**Bối cảnh sử dụng thực tế:**
- Người dùng cần rút toàn bộ ~500 GB ảnh và video từ Google Photos (qua Google Takeout) về lưu trữ lâu dài trên ổ cứng di động HDD 1 TB (~931 GB khả dụng trên Windows) để giải phóng dung lượng cloud; sau đó tiếp tục quản lý media sẵn có trên ổ cứng và nhập thêm từ máy tính, điện thoại, các cloud khác.
- Ưu tiên tối ưu thực tế cho ổ HDD di động 1 TB (ước tính chứa tối đa ~700 GB media để chừa ~200 GB an toàn cho hệ thống, staging và hiệu năng ổ cơ), đồng thời kiến trúc mở rộng không giới hạn dung lượng (nhiều TB, hàng trăm nghìn tệp về sau).
- Ứng dụng hoạt động **100% offline**, đóng gói dưới dạng **Portable App**: sao chép thư mục ứng dụng vào HDD di động, cắm sang bất kỳ máy tính Windows x64 tương thích nào và chạy trực tiếp mà không cần cài đặt.

---

## 2. Yêu cầu kiến trúc và mô hình lưu trữ

- **Công nghệ:** Ưu tiên WPF / .NET 10 (sử dụng thư viện UI hiện đại như WPF-UI / Fluent Design cho Dark Mode & Light Mode) và SQLite. Có thể đề xuất công nghệ khác nếu chứng minh được phù hợp hơn cho Portable Windows.
- **Đóng gói Portable thực tế (tách Deployer & App):**
  - Tách biệt rõ **2 thành phần**:
    - `LocalVault.Setup.exe` (**Portable Deployer & Updater**, chạy trên máy tính khi triển khai/cập nhật): cho phép chọn ổ cứng đích (ví dụ `E:\`), tự kiểm tra dung lượng trống và hệ thống tệp (`NTFS`/`exFAT`), triển khai mới bản Portable vào `E:\LocalVault\` kèm cấu trúc thư mục rỗng; hoặc **nâng cấp an toàn** trên thư mục đã có (tự sao lưu `vault.db` trước rồi chỉ cập nhật `LocalVault.exe` & `app/`, tuyệt đối không đụng vào `media/`, `data/`, `thumbnails/`, `backups/`). Không ghi Registry/Start Menu và không cần copy `LocalVault.Setup.exe` vào HDD.
    - `LocalVault.exe` (**Ứng dụng Portable chính**, nằm trên HDD): đóng gói **self-contained theo thư mục (`win-x64`)** để đảm bảo độ ổn định cao và tránh cơ chế giải nén native DLL ra `%TEMP%` của single-file. Hoạt động hoàn toàn độc lập, không lệ thuộc cứng vào `Setup.exe` (copy tay nguyên thư mục sang ổ dự phòng vẫn chạy bình thường).
  - Toàn bộ ứng dụng, media, database, thumbnail, cấu hình, log, file tạm và mô hình AI nằm trong thư mục dự án trên HDD.
  - **Không lưu trạng thái lâu dài trên máy đích:** Ứng dụng không chủ động ghi cấu hình, database, thumbnail cache hay log lâu dài vào `%APPDATA%` hoặc Windows Registry; mọi file tạm do ứng dụng tạo phải đặt trong thư mục `temp/` trên HDD hoặc tự dọn sạch khi thoát.
  - Sử dụng hoàn toàn **đường dẫn tương đối** để không bị lỗi khi ký tự ổ đĩa (`D:`, `E:`, `F:`...) thay đổi giữa các máy tính.
  - Có cơ chế **khóa phiên (single-instance lock file)** để ngăn mở 2 cửa sổ ứng dụng cùng lúc vào chung 1 database SQLite.
- **Mô hình lưu trữ tệp (Managed Library theo Năm → Quý):**
  - Tổ chức thư mục vật lý trong kho lưu trữ tự động theo **Năm → Quý (3 tháng / thư mục)** dựa theo ngày chụp chuẩn (`DateTaken`):
    - `media/2024/Q1/` (Tháng 1–3)
    - `media/2024/Q2/` (Tháng 4–6)
    - `media/2024/Q3/` (Tháng 7–9)
    - `media/2024/Q4/` (Tháng 10–12)
    - `media/UnknownDate/` (cho tệp chưa xác định được ngày chụp)
  - Album là **album ảo** quản lý trong database, không tạo bản sao vật lý.
  - Mọi chỉnh sửa thông tin (đổi ngày chụp, mô tả, tag, xoay hiển thị, gán tên người) là **non-destructive** (lưu trong SQLite, không ghi đè tệp media gốc trong kho).
  - **Kiểm tra dung lượng trước khi nhập:** Trước mọi phiên import, bắt buộc ước lượng dung lượng cần thiết và kiểm tra dung lượng trống trên HDD (chừa biên độ an toàn tối thiểu) để ngăn làm đầy cứng ổ đĩa.
  - **Ẩn thư mục nội bộ khỏi Thư viện ảnh Android (`.nomedia`):** Khi cắm ổ cứng di động trực tiếp vào điện thoại Android, mọi thư mục nội bộ không chứa media gốc của người dùng (`app/`, `cache/`, `thumbnails/`, `data/`, `staging/`, `backups/`, `models/`, `logs/`, `takeout_inbox/` và mọi thư mục cache/icon/bản đồ/tài nguyên mới phát sinh về sau) **bắt buộc** phải có tệp rỗng `.nomedia` để Android `MediaScanner` không quét nhầm icon ứng dụng (VLC), mảnh bản đồ (`cache/map_tiles/`) hay ảnh thu nhỏ thành album ảnh thiết bị. **Tuyệt đối không** đặt `.nomedia` tại thư mục gốc kho (`<VaultRoot>`) hoặc trong `media/`.
- **Không phụ thuộc hạ tầng ngoài:** Không máy chủ, không Docker, không tài khoản trực tuyến, không gọi API AI hay dịch vụ bản đồ bên ngoài.
- **Phát triển & kiểm thử:** Phát triển trên SSD máy tính, nhưng bắt buộc thiết kế và kiểm thử định kỳ trên HDD cơ thực tế.

---

## 3. Hỗ trợ định dạng Media (Giống Google Photos)

Bắt buộc nhúng sẵn decoder và trình phát media độc lập trong thư mục Portable (không phụ thuộc codec cài sẵn của Windows như WPF `MediaElement`/`BitmapImage` mặc định):

- **Ảnh:** JPG/JPEG, PNG, WEBP, GIF (ảnh động), HEIC/HEIF (iPhone), AVIF, BMP, TIFF và các định dạng RAW phổ biến (DNG, CR2, CR3, NEF, ARW).
- **Video:** MP4, MOV, MKV, AVI, WEBM (bao gồm H.264, H.265/HEVC, video 10-bit HDR).
- **Live Photos / Motion Photos:** Nhận diện, ghép cặp và phát lại giống Google Photos (Apple Live Photo gồm ảnh `.HEIC/.JPG` + video `.MOV`; Android/Pixel Motion Photo nhúng video trong `.JPG`).
- **Chuẩn hiển thị:** Xử lý đúng EXIF Orientation, màu sắc / HDR tone-mapping và múi giờ (Timezone) của ngày chụp.
- **Gợi ý kỹ thuật:** Nhúng `FFmpeg/ffprobe` để trích xuất metadata & tạo thumbnail video; dùng trình phát độc lập (`LibVLCSharp` hoặc `mpv`) và bộ giải mã ảnh đa định dạng (`Magick.NET`/`libheif`/`LibRaw`/`SkiaSharp`).

---

## 4. Giao diện, ngôn ngữ và chức năng

- **Ngôn ngữ hệ thống (UI):** Song ngữ **Tiếng Việt và Tiếng Anh**, chuyển đổi trong Settings.
- **Giao diện:** Hiện đại, trực quan tương tự Google Photos, hỗ trợ **Dark Mode và Light Mode**, tương thích đa mức DPI scaling (100%–200%, màn hình 4K).
- **Bố cục chính:** Thanh điều hướng (gom nhóm gọn gàng), thanh tìm kiếm thông minh, lưới ảnh theo dòng thời gian (kèm thanh trượt nhảy nhanh theo năm/tháng), bộ lọc nhanh và bảng thông tin chi tiết ảnh.
- **Các mục điều hướng (phân nhóm rõ ràng):**
  - *Chính:* Photos, Albums, Favorites, Recently Added.
  - *Khám phá (Explore):* People, Pets, Places, Documents, Screenshots, Videos, Live Photos.
  - *Quản lý:* Duplicates, Archive, Trash, Storage Management, Settings.
- **Tab Places (Offline):** Chỉ cần phân nhóm và tìm kiếm theo **Địa danh (Quốc gia → Tỉnh/Thành phố)** bằng cơ sở dữ liệu reverse-geocoding offline nhẹ (như GeoNames), không cần bản đồ tương tác online.
- **Thao tác cốt lõi:**
  - Xem ảnh toàn màn hình, zoom, pan, chuyển ảnh mượt; phát video có tua, âm lượng, tốc độ phát; phát Live Photo.
  - Chọn nhiều mục để thao tác hàng loạt (thêm album, yêu thích, lưu trữ, đưa vào thùng rác, xuất tệp).
  - Tạo, sửa, xóa album ảo; đánh dấu yêu thích; lưu trữ (Archive).
  - Xem đầy đủ metadata (tên, đường dẫn tương đối, dung lượng, độ phân giải, định dạng, thiết bị chụp, EXIF, GPS/địa danh, ngày chụp/ngày nhập).
  - **Xuất dữ liệu (Export):** Xuất ảnh/video hoặc album ra thư mục ngoài (tùy chọn giữ bản gốc hoặc kèm metadata) để tránh bị khóa dữ liệu trong ứng dụng.
  - **Quản lý dung lượng (Storage Management):** Thống kê tổng dung lượng ổ HDD, dung lượng kho media, thumbnail, staging, trash, dung lượng còn trống và phân bổ theo loại tệp / năm.

---

## 5. Nhập dữ liệu và tiếp nhận media có sẵn

### 5.1. Google Takeout Importer (Ưu tiên số 1) & Nhập cuốn chiếu (Rolling ZIP Import)
- **Nhập trực tiếp từ tệp `.zip` (Streaming Extract):** Đọc và giải nén trực tiếp từng tệp media trong RAM rồi ghi thẳng vào `media/YYYY/Q#/` mà **không cần giải nén toàn bộ gói ZIP ra ổ đĩa** — tránh nguy cơ tràn ổ 1 TB (500 GB ZIP + 500 GB giải nén + 500 GB kho).
- **Chế độ Thư mục chờ tải (`takeout_inbox/` — Rolling Import):**
  - Người dùng chỉ định thư mục nhận file tải về từ Google Takeout (trên HDD hoặc trên SSD máy tính để tăng tốc).
  - Ứng dụng tự động theo dõi thư mục, **chờ trình duyệt tải xong hoàn toàn** (bỏ qua `.crdownload`, `.part`, `.tmp` và file đang bị khóa ghi; kiểm tra cấu trúc ZIP hợp lệ trước khi xử lý).
  - Sau khi **100% nội dung trong một file ZIP** đã nhập vào kho và xác minh SHA-256 không có lỗi:
    - *Mặc định (an toàn):* Thông báo đã xác minh 100% và cung cấp nút xóa nhanh file ZIP đó để giải phóng dung lượng cho file tiếp theo.
    - *Tùy chọn tự động (opt-in do người dùng chủ động bật riêng cho thư mục `takeout_inbox/`):* Tự động xóa file ZIP sau khi xác minh 100% thành công; nếu phát sinh dù chỉ **1 tệp lỗi**, bắt buộc giữ nguyên file ZIP và cảnh báo người dùng.
- **Xử lý Metadata JSON an toàn & Ghép trễ xuyên nhiều file ZIP (Deferred Metadata Matching):**
  - Không phụ thuộc cứng vào độ dài cắt tên tệp cố định (vì Google có thể thay đổi quy tắc hậu tố JSON như `.supplemental-metadata.json`, đánh số `(1)`, `*-edited`).
  - **Không tự ghép bừa** khi kết quả không rõ ràng: ghi nhận các trường hợp không ghép được hoặc mơ hồ vào báo cáo để người dùng kiểm tra.
  - **Lưu giữ nguyên văn metadata JSON gốc** (nén gọn trong DB) để có thể tái phân tích về sau mà không mất thông tin.
  - **Hỗ trợ ghép xuyên nhiều gói ZIP (kể cả khi nhập cuốn chiếu):** Ảnh ở `takeout-001.zip` nhưng file JSON/Album nằm ở `takeout-007.zip` vẫn ghép chính xác — lưu sẵn các JSON chưa khớp vào bảng chờ trong SQLite; khi file khớp xuất hiện ở ZIP sau, tự cập nhật ngày chụp chuẩn, GPS, mô tả, `favorited`, `archived`, `trashed`, `people`, gắn vào album ảo và tự điều chỉnh thư mục `media/YYYY/Q#/` nếu ngày chụp chuẩn thay đổi.
  - Ảnh xuất hiện ở cả thư mục Năm và thư mục Album trong Takeout chỉ lưu **1 bản vật lý** và gắn vào album ảo tương ứng.
- **Báo cáo đối soát sau Import (Import Verification Report):** Xuất và lưu chi tiết: tổng tệp nguồn, số tệp đã nhập & xác minh SHA-256 thành công, số tệp trùng chờ duyệt, số tệp thiếu/mơ hồ JSON và danh sách tệp lỗi — giúp người dùng yên tâm kiểm chứng trước khi xóa dữ liệu trên Google Photos.

### 5.2. Quét & Tiếp nhận media sẵn có trên ổ đĩa (Existing Drive Scanner)
- Hỗ trợ quét toàn bộ ảnh/video đã tồn tại sẵn trên chính ổ HDD đang chạy ứng dụng hoặc ổ đĩa khác (tự động bỏ qua thư mục hệ thống Windows, `$RECYCLE.BIN`, `System Volume Information` và chính thư mục kho của ứng dụng).
- **Xem trước trước khi thực thi (Dry-run Preview):** Hiển thị danh sách thư mục có media, số lượng tệp, tổng dung lượng, số tệp dự kiến trùng lặp với kho hiện tại và kiểm tra dung lượng trống khả dụng.
- Người dùng chủ động tick chọn các thư mục muốn đưa vào sự quản lý và sắp xếp theo cấu trúc `media/YYYY/Q#/` của ứng dụng.
- **Chế độ xử lý an toàn:**
  - *Mặc định:* **Sao chép (Copy)** vào kho, tuyệt đối không xóa hay sửa tệp gốc bên ngoài.
  - *Tùy chọn tiết kiệm dung lượng (opt-in, chỉ áp dụng cho dữ liệu nằm sẵn trên cùng ổ đĩa HDD):* Cho phép người dùng chủ động chọn **Di chuyển (Move)** vào kho (chuyển vị trí tức thì trên cùng phân vùng, không phát sinh thêm dung lượng trùng lặp), kèm hộp thoại xác nhận rõ ràng và ghi nhật ký di chuyển chi tiết.

### 5.3. Nhập từ các nguồn khác
- Nhập từ tệp lẻ, thư mục máy tính, điện thoại, thẻ nhớ hoặc ổ cứng ngoài (mặc định luôn là Copy nguyên bản, không xóa nguồn).
- Hỗ trợ tạm dừng, tiếp tục và khôi phục phiên nhập bị gián đoạn; phát hiện thay đổi bên ngoài trong kho (tệp bị thiếu, bị hỏng hoặc thêm thủ công).

---

## 6. Phát hiện trùng lặp & Chính sách vòng đời dữ liệu

Kiểm tra trùng lặp trên toàn bộ thư viện hiện có và trong chính lô dữ liệu đang nhập:

- **Trùng tuyệt đối:** Sử dụng **SHA-256** (kể cả khi đổi tên hoặc nhập khác thời điểm). Với video dung lượng lớn trên HDD, tối ưu kiểm tra 2 tầng (`FileSize` + `Partial Hash` đầu/giữa/cuối) kết hợp tính full SHA-256 để tránh nghẽn đĩa.
- **Trùng tương tự (Near-duplicate):** Sử dụng perceptual hashing (pHash/dHash) và/hoặc vector embedding AI local cho ảnh. Video tương tự triển khai ở giai đoạn sau.
- **Tối ưu dung lượng Staging theo loại trùng:**
  - *Trùng tuyệt đối 100% (trùng SHA-256):* **Không bắt buộc sao chép bản vật lý nặng nề vào staging** (vì ảnh cũ trong kho giống hệt từng bit để xem đối chiếu); chỉ lưu thông tin đối chiếu, đường dẫn/nguồn nhập và metadata/album bổ sung trong DB để người dùng xác nhận.
  - *Trùng tương tự (khác SHA-256):* Nếu nguồn là file ZIP tạm hoặc ổ ngoài sắp rút, sao chép bản tạm vào `staging/duplicates/` để người dùng luôn xem so sánh cạnh nhau và giữ lại được sau khi xóa ZIP / rút ổ ngoài.
- **Giao diện xử lý trùng:** Hiển thị ảnh cũ & mới cạnh nhau kèm tên, dung lượng, độ phân giải, ngày chụp, ngày nhập, mức độ tương đồng; cho phép giữ bản hiện có, giữ cả hai, thay thế bản cũ (đưa bản cũ vào Trash), xử lý sau, hỗ trợ xác nhận hàng loạt và lưu lịch sử quyết định.

### Chính sách vòng đời dữ liệu (Tách bạch rõ ràng, không mâu thuẫn)

| Khu vực | Chính sách bắt buộc |
| :--- | :--- |
| **Duplicates (Ảnh trùng chờ xác nhận)** | **KHÔNG bao giờ tự động xóa.** Giữ nguyên trạng thái chờ cho đến khi người dùng chủ động quyết định (chỉ hiển thị thông báo nhắc số lượng & dung lượng đang chờ xử lý). |
| **Trash (Thùng rác)** | Ảnh bị xóa lưu mốc `trashed_at` và có thể khôi phục bất kỳ lúc nào. Sau **30 ngày** (khi người dùng bật chính sách tự dọn trong Settings), sẽ xóa vĩnh viễn cả tệp vật lý trong kho lẫn bản ghi DB. Do là ổ HDD rời không cắm thường xuyên, chỉ kiểm tra & dọn **khi người dùng cắm ổ và mở ứng dụng**, bắt buộc hiển thị **thông báo rõ ràng cùng thanh tiến trình đang dọn dẹp** (và có nút Empty Trash thủ công kèm xác nhận). |
| **Tệp tạm lỗi khi import (`staging/temp/`)** | Tự động kiểm tra và dọn sạch sau khi xác nhận không còn phiên import nào đang sử dụng hoặc cần khôi phục. |

### Quyết định nghiệp vụ đã chốt bởi Chủ sản phẩm (Bắt buộc tôn trọng khi nghiệm thu)
1. **Locked Folder & Thùng rác:** Ảnh/video trong `Locked Folder` khi bị xóa được phép đưa vào **Thùng rác chung** để quản lý tập trung (không cần tách Thùng rác riêng). Ở trạng thái hoạt động bình thường (chưa xóa), dữ liệu Locked vẫn phải tách biệt tuyệt đối khỏi Thư viện, Album thường, Tìm kiếm, Kỷ niệm, People, Địa điểm và Trùng lặp.
2. **Giải phóng dung lượng gói ZIP/RAR nguồn:** Khi kéo thả ZIP/RAR từ vị trí bất kỳ, mặc định giữ nguyên tệp nguồn để an toàn; riêng gói Takeout `.zip` trong `takeout_inbox/` khi bật tùy chọn tự xóa sẽ **tự động xóa file ZIP sau khi xác minh 100% nội dung bên trong đã an toàn** (0 lỗi, 0 tệp không hỗ trợ bị bỏ qua, 0 JSON lỗi/mơ hồ, tệp đích trong kho khớp SHA-256).
3. **Bản đồ tương tác (Places Map) & Mini-Map Info:** Chủ sản phẩm chủ động chọn hiển thị nền bản đồ **OpenStreetMap** (miễn phí, không API key, tự lưu cache cục bộ tại `cache/map_tiles/osm/`) cùng nút mở tọa độ trên **Google Maps** của trình duyệt. Toàn bộ ảnh/video gốc, DB và AI Local vẫn xử lý 100% cục bộ, không gửi ảnh ra ngoài.
4. **Chính sách Thùng rác 30 ngày:** Ưu tiên nhắc và chờ người dùng xác nhận thủ công thay vì tự xóa âm thầm.

---

## 7. Tìm kiếm 3 lớp và AI Local (Song ngữ Việt – Anh)

### Cơ chế tìm kiếm kết hợp (Hybrid Search)
1. **Lớp 1 — Metadata & Bộ lọc cấu trúc (SQLite Index):** Ngày/tháng/năm/khoảng thời gian (ngày chụp hoặc ngày nhập), tên tệp, định dạng, dung lượng, độ phân giải, loại media, thiết bị chụp, địa danh (Quốc gia/Thành phố), album, tag, yêu thích, lưu trữ, người, thú cưng, tài liệu, screenshot.
2. **Lớp 2 — Tìm chữ trong ảnh (OCR Full-Text Search — SQLite FTS5):** Hỗ trợ tìm văn bản tiếng Việt có dấu và không dấu, tiếng Anh trong tài liệu, hóa đơn, ảnh chụp màn hình.
3. **Lớp 3 — Tìm kiếm ngôn ngữ tự nhiên (AI Semantic Search):** Dùng vector embedding đa ngôn ngữ (Việt & Anh) kết hợp lọc cấu trúc ở Lớp 1.

### AI Local (Triển khai theo từng giai đoạn, miễn phí mã nguồn mở 100%)
- Tính năng:
  1. Nhận diện & phân nhóm khuôn mặt (**People** — hỗ trợ đặt tên, gộp cụm, tách cụm, ẩn khuôn mặt).
  2. Phân loại thú cưng (**Pets**).
  3. Nhận diện **Screenshots** và **Documents**.
  4. **OCR** hỗ trợ **Tiếng Việt có dấu và Tiếng Anh**.
  5. **Tìm kiếm nội dung ảnh bằng ngôn ngữ tự nhiên** hỗ trợ **Tiếng Việt và Tiếng Anh** (ví dụ Multilingual CLIP / SigLIP bản ONNX nén nhẹ).
  6. Phát hiện ảnh tương tự bằng embedding.
- **Vận hành an toàn trên GPU 4 GB VRAM & Bảo vệ HDD cơ:**
  - Cấu hình phát triển: Intel i5-12400F, RAM 32 GB, GPU 4 GB VRAM.
  - Dùng **ONNX Runtime + DirectML** (tận dụng GPU đa hãng NVIDIA/AMD/Intel trên Windows) và tự động fallback mượt sang **CPU** khi máy đích không có GPU rời.
  - Chạy AI theo **hàng đợi nền tuần tự từng model/batch** để không vượt quá 4 GB VRAM.
  - **Bảo vệ ổ HDD cơ:** AI ưu tiên đọc từ **thumbnail** đã tạo sẵn (trừ OCR tài liệu độ phân giải cao khi cần), giới hạn đọc đĩa **tuần tự 1–2 luồng nhẹ nhàng** để tránh làm đầu từ ổ cơ hoạt động gắt/nóng ổ, có nút **Pause / Resume** và kích hoạt chủ động theo ý người dùng.
  - Tách các tệp model vào thư mục `models/` trên HDD; ứng dụng hoạt động hoàn toàn bình thường ngay cả khi chưa cài model AI. Mọi kết quả AI đều cho phép chỉnh sửa thủ công.

---

## 8. Tính nhất quán dữ liệu, An toàn & Mục tiêu Benchmark trên HDD

- **Kiểm soát tính nhất quán giữa Database và tệp vật lý (Crash Recovery):**
  - Không chỉ dựa vào atomic write hay SQLite transaction riêng lẻ.
  - Duy trì **nhật ký trạng thái nhập dữ liệu (Import Intent Log / State Machine)** cho từng tệp: `PENDING → COPYING (.part) → VERIFIED (SHA-256) → COMMITTED`.
  - Khi khởi động lại ứng dụng sau sự cố tắt đột ngột hoặc rút HDD giữa chừng, tự động chạy **quy trình đối soát & khôi phục (Startup Reconciliation)**: xử lý tệp `.part` dở dang, phát hiện tệp mồ côi chưa `COMMITTED` hoặc bản ghi chưa khớp tệp thật, đưa hệ thống về trạng thái nhất quán trước khi cho phép tiếp tục (Resume).
- **Tối ưu HDD cơ (700 GB / ~120.000–180.000+ tệp):**
  - UI virtualization, lazy loading, giới hạn RAM ổn định khi duyệt thư viện.
  - Lưu thumbnail tối ưu cho HDD cơ (sharded folders 2 cấp `aa/bb/` định dạng WebP hoặc packfile/SQLite thumbnail cache) tránh hàng trăm nghìn file nhỏ nằm phẳng trong 1 thư mục.
  - Tối ưu SQLite an toàn trên ổ di động NTFS/exFAT.
- **Sao lưu & Toàn vẹn dài hạn:**
  - Tự động sao lưu database định kỳ trong `backups/` (lưu ý rõ backup trên cùng HDD chỉ phục hồi lỗi DB, **không thay thế backup phần cứng** — cung cấp tính năng xuất bản sao lưu sang ổ đĩa khác và nhắc người dùng sao lưu định kỳ sang ổ thứ 2).
  - Công cụ kiểm tra toàn vẹn (Integrity / Bit-rot check) đối chiếu lại SHA-256 tệp thực tế với DB để phát hiện hỏng sector hoặc tệp mất tích.
- **Mục tiêu hiệu năng (Benchmark có điều kiện đo rõ ràng):**
  - Coi các chỉ số sau là **mục tiêu tối ưu cần benchmark và ghi nhận số liệu thực tế trên HDD USB 3.0** (phân biệt rõ cold-start vs warm-start, thư viện đã lập chỉ mục đầy đủ có sẵn thumbnail):
    - Thời gian hiển thị khung lưới ảnh đầu tiên (Time-to-First-Frame) với ~100.000 tệp: mục tiêu < 5 giây.
    - Cuộn dòng thời gian mượt, RAM duyệt thư viện ổn định (< 1.5 GB).
    - Tìm kiếm/lọc metadata: mục tiêu < 500 ms.
- **Kiểm thử tự động (Automated Tests):** Bắt buộc có unit test & integration test cho: đường dẫn tương đối & đổi ký tự ổ đĩa, phân chia Năm/Quý, Google Takeout parser (gồm multi-ZIP, deferred JSON, case mơ hồ), Rolling ZIP Import, Existing Drive Scanner (dry-run, copy/move), trùng lặp SHA-256 + staging, Crash Recovery sau gián đoạn, và cơ chế dọn Trash 30 ngày.

---

## 9. Dự án tham khảo

Nghiên cứu kiến trúc, UX và giải pháp kỹ thuật từ:
- Immich: https://github.com/immich-app/immich
- digiKam: https://invent.kde.org/graphics/digikam
- XnView MP: https://www.xnview.com/en/xnview-mp/
- Hydrus Network: https://github.com/hydrusnetwork/hydrus
- Tonfotos: https://tonfotos.com/

Chỉ dùng để tham khảo; nếu tái sử dụng mã nguồn hoặc thư viện bên thứ ba phải kiểm tra và ghi rõ giấy phép (license).

---

## 10. Quy trình triển khai theo giai đoạn

**Bước 0 — Khảo sát & Bản thử nghiệm (PoC):**
Kiểm tra môi trường phát triển, đề xuất kiến trúc + cấu trúc thư mục Portable, và xây dựng bản thử nghiệm nhỏ để chứng minh:
- Chạy portable self-contained theo thư mục từ HDD (không cần cài runtime/codec).
- Database, cấu hình, media (chia Năm/Quý), thumbnail và staging lưu đúng cấu trúc tương đối.
- Đổi ký tự ổ đĩa không làm mất thư viện.
- Nhập mẫu trực tiếp từ file ZIP giả lập Google Takeout (kèm kịch bản 2 ZIP tách ảnh & JSON), lập chỉ mục, hiển thị ảnh/video (bao gồm HEIC/MP4).
- Phát hiện ảnh trùng, xử lý theo đúng quy tắc staging & yêu cầu xác nhận.
- Kiểm chứng khôi phục an toàn khi giả lập gián đoạn giữa chừng và không làm thay đổi tệp nguồn.

**Các giai đoạn phát triển tiếp theo (sau khi PoC đạt yêu cầu):**
1. Nền tảng Portable App (`LocalVault.exe`) + Trình triển khai/nâng cấp gọn nhẹ (`LocalVault.Setup.exe`), SQLite schema, cấu trúc Năm/Quý, lock file, Crash Recovery journal, backup DB, song ngữ Việt–Anh.
2. Core Media Engine: giải mã ảnh/video/Live Photo portable, tạo thumbnail tối ưu HDD, trình xem ảnh & phát video.
3. **Google Takeout Importer** đầy đủ (Streaming Multi-ZIP, Rolling Inbox Watch Mode, Deferred JSON Matching, giữ JSON gốc, Báo cáo đối soát SHA-256) + **Existing Drive Scanner** (quét ổ có sẵn, dry-run, copy/move) + General Importer.
4. Hệ thống phát hiện trùng lặp (SHA-256 2 tầng + pHash), Staging tối ưu, giao diện so sánh & lưu lịch sử quyết định.
5. Album ảo, bộ lọc & tìm kiếm cấu trúc, Places (GeoNames offline), Favorites, Archive, Trash (tự dọn 30 ngày khi cắm ổ có thông báo & thanh tiến trình), Export, Storage Management.
6. Hoàn thiện UI/UX (Dark/Light mode, timeline scrubber mượt, chọn hàng loạt, đa DPI).
7. Tích hợp AI Local (ONNX Runtime + DirectML/CPU, hàng đợi tuần tự tối ưu 4 GB VRAM, đọc thumbnail 1–2 luồng bảo vệ HDD): People, Pets, Screenshots, Documents, OCR Việt–Anh, Tìm kiếm ngôn ngữ tự nhiên Việt–Anh.
8. Benchmark tải lớn trên HDD thực tế, kiểm tra toàn vẹn (bit-rot) và kiểm thử di chuyển giữa nhiều máy Windows khác nhau.

> **Quy tắc an toàn kiểm thử:** Tuyệt đối không dùng dữ liệu thật 500 GB của người dùng để test các tính năng import/xóa/di chuyển cho đến khi mọi bài test trên bộ dữ liệu giả lập đạt 100%.

---

## 11. Quy tắc bắt buộc đối với Coding Agent

### Rule 1 — Tư duy phản biện (Critical Thinking) — BẮT BUỘC
- **Không chấp nhận hay triển khai mù quáng** bất kỳ yêu cầu, giả định hoặc thiết kế nào nếu phát hiện mâu thuẫn logic, rủi ro mất/hỏng dữ liệu, nút thắt hiệu năng (đặc biệt trên HDD cơ 1 TB hoặc GPU 4 GB VRAM), giới hạn của Windows/.NET/SQLite, hoặc phương án kỹ thuật kém tối ưu.
- Khi thấy rủi ro hoặc cách làm tốt hơn, **bắt buộc chủ động phản biện trước khi code**: chỉ rõ vấn đề cụ thể, phân tích đánh đổi (trade-offs), và đề xuất phương án thay thế thực tế.
- Đặt **an toàn dữ liệu lâu dài của người dùng** lên cao hơn tốc độ hoàn thành hay việc chiều ý ngắn hạn.

### Rule 2 — Kỷ luật triển khai & Kiểm chứng
- Chủ động nghiên cứu, đề xuất kiến trúc, triển khai và kiểm thử từng giai đoạn. Không triển khai dàn trải mọi tính năng cùng lúc khi nền tảng chưa được kiểm chứng.
- Duy trì và cập nhật thường xuyên bộ tài liệu dự án (`ARCHITECTURE.md`, `PROGRESS.md`, `HANDOFF.md`) sau mỗi cột mốc để bất kỳ agent nào khác cũng có thể tiếp quản liền mạch.
- Phân biệt rõ ràng trạng thái từng tính năng: **Đã triển khai**, **Đã kiểm thử (tự động / thủ công)**, và **Chưa kiểm thử**. Không báo cáo hoàn thành nếu chỉ mới tạo giao diện giả lập (mock UI).

**Bước đầu tiên cần thực hiện:** Khảo sát môi trường máy phát triển, phản biện lại các điểm rủi ro kỹ thuật (nếu có) trong đặc tả này, đề xuất kiến trúc chi tiết + cấu trúc thư mục Portable, và lập kế hoạch triển khai Bước 0 (PoC).
