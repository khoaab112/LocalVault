# LocalVault 2.2.0 và LocalVault Sync

## Cài và ghép nối

1. Trên Windows 10/11 x64, chạy `publish/release/LocalVault-Setup-v2.2.0/LocalVault.Setup.exe` cùng thư mục `payload`. Dùng kho thử riêng trước khi áp dụng cho kho chính. Đóng bản cũ trước khi nâng cấp và giữ bản sao dự phòng độc lập.
2. Cài `publish/release/LocalVault-Sync-v2.2.0-debug.apk` trên Android 10 trở lên. Đây là bản thử ký bằng khóa debug của máy build. Khi phát hành cần ký APK bằng khóa phát hành riêng và giữ khóa cho các lần cập nhật.
3. Đặt PC và Android trên cùng mạng nội bộ tin cậy. PC có thể nối dây. Cho phép LocalVault qua tường lửa Windows trên mạng riêng nếu được hỏi. Cần TCP và UDP 48672. Không chuyển tiếp cổng ra Internet.
4. Trên PC, chọn **Đồng bộ điện thoại → Thêm thiết bị**. Trên Android chọn **Quét QR ghép nối** và cấp quyền camera. Mã hết hạn sau 3 phút và chỉ nhận một yêu cầu.
5. Kiểm tra tên máy trên PC. Chọn thiết bị mới hoặc khôi phục một thiết bị đã lưu rồi chọn **Cho phép**. Khôi phục vô hiệu hóa thông tin kết nối cũ. Nếu đã đổi tài khoản Windows hoặc máy PC, dùng QR mới và khôi phục để giữ lịch sử.
6. Cấp quyền đọc toàn bộ ảnh, video và vị trí gốc của nội dung đa phương tiện trên Android để giữ metadata. Cho phép thông báo khi truyền nền. Chọn album trên PC hoặc điện thoại. Sau lần đầu, mở hai ứng dụng theo thứ tự bất kỳ. Thay đổi album có thể mất vài giây để hiển thị.
7. **Tạm dừng** giữ trạng thái giữa các phiên. **Quét lại** trên PC yêu cầu đọc lại SHA-256, có thể mất nhiều thời gian. **Thu hồi** ngắt quyền của thiết bị. Thao tác bỏ chọn album giữ nguyên ảnh đã nhập.

## Hàng đợi sao lưu

- Trên Android, lưu lựa chọn thư mục qua USB hoặc Wi-Fi sẽ đưa bạn về màn **Sao lưu**. Sau khi chọn **Lưu và sao lưu**, có thể đóng cửa sổ **Đồng bộ điện thoại**. Mở **Hàng đợi** để xem từng máy, số thư mục, trạng thái và tiến độ. Hàng đợi giữ dòng theo dõi cho máy có thư mục đã chọn, kể cả sau khi hoàn tất. Bộ đếm bên ngoài chỉ tính đợt đang chạy hoặc đang chờ.
- Mỗi điện thoại có nút **Tạm dừng** và **Tiếp tục** riêng. Nút tạm dừng nhập tệp trên thanh công cụ chỉ điều khiển các đợt nhập trên PC. Sao lưu điện thoại có thể chạy cùng lúc với nhập tệp.
- Để đóng cửa sổ chính mà vẫn nhận tệp, bật **Chạy dưới khay khi đóng cửa sổ**. Thoát hẳn ứng dụng hoặc tắt PC sẽ ngắt truyền. Mở lại cùng kho và kết nối điện thoại để tiếp tục.
- Khi chuyển ứng dụng hoặc khóa màn hình, đợt đang chạy tiếp tục với thông báo tiến độ. Nếu mất kết nối, ứng dụng thử lại trong tối đa 10 phút. Bật **Tự động tìm PC và sao lưu khi chạy nền** nếu muốn tiếp tục tìm PC sau khoảng này và theo dõi ảnh mới sau khi hoàn tất. Tùy chọn này có thể tiêu tốn thêm pin.
- Nếu điện thoại thường ngắt sao lưu, dùng **Mở cài đặt ứng dụng** để kiểm tra giới hạn pin và thông báo. Trên Xiaomi, chọn chế độ pin **Không hạn chế** nếu có. Android vẫn có thể giới hạn thời gian chạy dịch vụ. Sau khi buộc dừng, khởi động lại máy hoặc bị hệ thống dừng, mở lại LocalVault Sync để tiếp tục. Tùy chọn chạy nền không tự bỏ tạm dừng.

## Phục hồi

- Nếu rớt mạng, mở lại hai ứng dụng khi mạng sẵn sàng. Đừng xóa `staging/phone`. Khi rút ổ, đóng ứng dụng và gắn lại đúng kho trước khi mở lại nếu Windows mất khóa tệp.
- Khi đổi IP, ứng dụng thử tìm PC bằng broadcast IPv4. Wi-Fi khách, mạng tách VLAN hoặc chặn broadcast có thể làm thiết bị không tìm thấy nhau. Chỉ hỗ trợ địa chỉ riêng IPv4, link-local và loopback. Một tiến trình lắng nghe trên mỗi PC tại cùng cổng.
- Dùng **Quét lại** để tìm bản bị hỏng. Khi sửa bản hỏng, bản cũ được giữ dưới dạng `.damaged` trong staging. Tệp trong thùng rác cần được khôi phục từ thùng rác. Sau khi xóa vĩnh viễn trên PC, chọn **Quét lại → Sao lưu lại tệp đã xóa** trên PC. Bản gốc phải còn trong thư mục đã chọn trên điện thoại. Nếu đang tạm dừng, chọn **Tiếp tục** để bắt đầu.
- Android nhận diện album bằng volume và đường dẫn tương đối. Nếu đổi thẻ hoặc đổi đường dẫn, kiểm tra album cũ và chọn lại album mới. Hai thư mục trùng tên ở vị trí khác nhau vẫn được tách riêng.
- Mặc định không chạy cùng Windows, không thu nhỏ xuống khay khi đóng và không tìm PC sau khi rời Android. Có thể bật từng mục trong giao diện. Tùy chọn khởi động Windows ghi vào Run của người dùng hiện tại và cần thiết lập lại nếu đổi ký tự ổ. Android dùng dịch vụ foreground cho đợt truyền đang chạy, có thể bị hệ điều hành dừng. Mở lại ứng dụng để tiếp tục.

## Build

Cần .NET SDK 10, JDK 17, Android SDK 36, biến môi trường ANDROID_HOME. Gradle Wrapper tải phụ thuộc lần đầu. Dùng PowerShell tại gốc kho mã.

```powershell
dotnet build LocalVault.slnx
dotnet test LocalVault.slnx
.\scripts\build-local.ps1
.\android\gradlew.bat -p android assembleDebug
adb install -r android\build\outputs\apk\debug\LocalVaultSync-debug.apk
```

## Kiểm thử 2.0.0

- 73/73 kiểm thử .NET đạt trên Windows. Bộ thử 20.000 nguồn tạo dữ liệu mẫu trên đĩa và lịch sử SQLite. 19.900 mục được bỏ qua, 5 mục khớp bản có sẵn, 95 lần gửi nội dung. Lần đối chiếu tiếp theo không yêu cầu gửi lại. Đây là phép thử tầng lưu trữ, chưa đo tốc độ LAN với 20.000 tệp thật.
- Kiểm thử tự động bao gồm mở lại kho sau khi truyền dở, mất phản hồi cuối, sai hash, thiếu chỗ theo mức dự phòng, khôi phục kết nối, nhiều nguồn, xung đột cấu hình, thu hồi, xóa chủ động, mất bản gốc, sửa bản hỏng và MP4 nhúng đến khác phiên.
- Android 15 x86_64 giả lập kết nối đến máy chủ HTTPS trong kho tạm. Lần ghép đầu dùng nội dung QR qua dữ liệu thử và xác nhận tự động trong chương trình thử. Ảnh đầu 223.057 byte khớp SHA-256. Mở Android trước khi PC khởi động lại chỉ gửi ảnh mới 9.986 byte. Buộc dừng Android ở 4.194.304 byte của video 38.607.437 byte, mở lại gửi 34.413.133 byte còn lại, SHA-256 khớp. Đã kiểm tra giữ tạm dừng sau khi mở lại.
- Chưa kiểm chứng trên điện thoại vật lý, quét QR bằng camera, thay đổi IP qua router thật, giới hạn nền của từng hãng, mất kết nối ổ USB thật, thay máy Windows hoặc tải dài trên HDD. Cần kiểm chứng các trường hợp này trước khi triển khai rộng.
- Đã kiểm tra phiên bản của LocalVault.App.exe, thư viện Kestrel, QRCoder và chữ ký APK. Đã mở bản Windows đóng gói trong kho thử PhoneTestVault. Cửa sổ phản hồi, dịch vụ HTTPS lắng nghe trên cổng 48672 và trả HTTP 401 khi gọi /config không có thông tin xác thực. Công cụ điều khiển giao diện bị chặn khi nhận nhầm danh tính cửa sổ, chưa kiểm tra thao tác bấm menu và hiển thị QR.
- Sau khi bổ sung AndroidX Core, đã bấm Quét QR ghép nối trên Android 15 giả lập và xác nhận trình quét mở được camera. Chưa thử đọc mã qua camera điện thoại thật.

## Phân biệt thiết bị

Cập nhật cả hai ứng dụng. Nếu máy đã kết nối, mở LocalVault Sync để cập nhật hồ sơ qua phiên đã xác thực trước khi quét lại QR. Trên Android có thể chọn **Đổi tên thiết bị**. Để trống để dùng tên Android, nếu hệ điều hành không cung cấp tên thì dùng tên model. Tên riêng chỉ áp dụng trong LocalVault.

PC và điện thoại hiển thị cùng mã ngắn 8 ký tự. PC đối chiếu toàn bộ mã băm của ANDROID_ID theo ứng dụng và người dùng, hoặc mã ngẫu nhiên lưu tại máy khi không lấy được ANDROID_ID. Mã ngắn chỉ để đối chiếu. Quyền truy cập vẫn cần xác nhận trên PC và token riêng. Nếu khôi phục cài đặt gốc, đổi hồ sơ Android, thay khóa ký hoặc mất mã ngẫu nhiên khi cài lại, ứng dụng có thể nhận diện là máy mới. Khi ghép lại cùng mã, PC giữ lịch sử và cấp token mới. Hồ sơ cũ chưa có mã chỉ được khôi phục thủ công khi ghép nối. Không chọn hồ sơ máy ảo cho điện thoại thật.

Đã kiểm tra 75/75 bài .NET, gồm hai máy cùng tên và trùng 8 ký tự đầu, cập nhật tên, nhận lại hồ sơ sau khi thu hồi và giữ lịch sử nguồn. Đã kiểm tra hiển thị mã trên máy ảo. Chưa xác nhận tên hệ thống thực tế trên Xiaomi.

## Thư mục và thông báo ghép nối

Cài cả APK và bản Windows mới. Khi quét đúng QR và kết nối được PC, Android hiện **Đang chờ xác nhận từ máy chủ**. Chỉ sau khi nhận thông tin kết nối từ PC và lưu được vào máy, Android mới báo **Đã ghép nối thành công**. Mã không hợp lệ, hết hạn hoặc bị từ chối sẽ có thông báo riêng.

Trong **Thư mục sao lưu**, chạm vào thẻ để chọn hoặc bỏ chọn. Dùng **Chọn tất cả** cho danh sách hiện tại. Bấm **Lưu và sao lưu** để áp dụng. Nhấn giữ thẻ trên Android hoặc trỏ chuột trên PC để xem đường dẫn. Các thư mục mới không tự được chọn. Bỏ chọn không xóa dữ liệu trong kho.

Khi mở quản lý thiết bị, PC đã ghép nối có thể xem ảnh đại diện của cả thư mục chưa chọn. Android gửi ảnh JPEG 160 × 160 qua HTTPS, ghép 4 ảnh nếu có ít nhất 4 mục. PC chỉ giữ các ảnh này trong bộ nhớ khi cửa sổ mở. Máy cần kết nối để nhận bản xem trước. Ảnh và video gốc chỉ được truyền từ các thư mục đã lưu lựa chọn.

76/76 bài kiểm thử .NET đạt. Máy ảo Android 15 đã hiện thông báo chờ và thành công với dữ liệu QR thử, máy chủ thử phản hồi trễ. Đã kiểm tra nhận ảnh thu nhỏ, chọn nhiều thư mục, lưu, mở lại và bỏ chọn. Chưa kiểm tra bản này trên Xiaomi thật.

## Tải từ PC về điện thoại (v2.1.0)

### Thao tác và quyền nhận

- Khi chọn ảnh hoặc video trong thư viện trên PC (ngoài Thùng rác và Thư mục khóa), nút xanh **Tải về điện thoại** xuất hiện ngay trước **Thêm album** nếu có ít nhất một thiết bị đã ghép nối Wi-Fi, đang trực tuyến và hỗ trợ nhận tệp (v2.1.0+). Trạng thái nút tự cập nhật theo kết nối ngay cả khi vùng chọn không đổi.
- Hộp thoại chọn thiết bị tự chọn khi chỉ có một máy trực tuyến; nếu có nhiều máy sẽ hiện tên, mã ngắn, trạng thái quyền nhận và dung lượng trống của từng máy. Khi máy đang chọn mất kết nối, ứng dụng không tự chuyển sang máy khác.
- Trước khi gửi, PC đối chiếu với Android (**Đang kiểm tra…**) để thống kê tổng số mục, số đã có trên điện thoại, số cần tải, dung lượng cần thêm và thông báo **Lưu vào album LocalVault**. Nếu không đủ dung lượng, không còn mục cần tải hoặc điện thoại chưa bật quyền nhận, nút gửi bị vô hiệu hóa kèm giải thích.
- Trên Android, quyền **Cho phép nhận tệp từ PC này** nằm trong mục cài đặt, gắn riêng với từng PC đã ghép nối và mặc định tắt. Thiết bị cũ hoặc chưa cấp quyền sẽ được hướng dẫn bật trước lần nhận đầu tiên.

### Album LocalVault và chống sao lưu vòng lặp

- Ảnh và video tải về cùng lưu vào `Pictures/LocalVault/` trên bộ nhớ dùng chung qua Android `MediaStore` (`RELATIVE_PATH` + `IS_PENDING`). Tệp chỉ được công bố (`IS_PENDING = 0`) sau khi khớp đủ số byte và `SHA-256`; phần tải dở sẽ bị xóa khi hủy hoặc lỗi.
- Giữ nguyên byte gốc, EXIF, ngày chụp và video. Khi trùng tên nhưng khác nội dung trong `Pictures/LocalVault/`, tự thêm hậu tố `(2)`, `(3)` để tránh ghi đè.
- Ảnh động dạng nhúng MP4 (Motion Photo) giữ nguyên cấu trúc gốc khi truyền byte trực tiếp. Với Live Photo có tệp video đi kèm rời trong kho, cả ảnh và video đi kèm được đưa vào hàng đợi tải về cùng album `LocalVault` (trình xem thư viện trên một số máy Android có thể hiển thị thành ảnh và video ngắn riêng thay vì gộp thành Live Photo).
- Nếu tệp có cùng `SHA-256` đã tồn tại trong phạm vi Android đọc được, ứng dụng báo **Đã có trên điện thoại**, giữ nguyên vị trí cũ và bỏ qua. Nếu người dùng xóa bản cũ trên điện thoại, lần gửi sau sẽ cho tải lại.
- Sau khi lưu thành công, PC ghi liên kết giữa tệp trong kho, thiết bị và URI Android (`phone_download_links` + `phone_sources`). Album `LocalVault` không tự bật sao lưu; nếu người dùng chủ động chọn sao lưu album này, cơ chế đối chiếu nội dung vẫn bỏ qua tệp đã có trong kho để tránh vòng lặp.

### Truyền, bảo mật và phục hồi

- Toàn bộ quá trình đối chiếu và truyền luồng dùng kết nối LAN HTTPS đã xác thực (`Bearer` token + TLS pinning). PC kiểm tra quyền trên từng yêu cầu, chặn tệp trong Thư mục khóa, Thùng rác và đường dẫn ngoài kho. Khi thu hồi thiết bị, trigger SQLite và `PhoneHost` lập tức dừng luồng và vô hiệu hóa các tác vụ tải xuống cũ.
- Hàng đợi trên PC hiển thị rõ chiều truyền (`Tải về điện thoại (PC → Điện thoại)` vs `Sao lưu (Điện thoại → PC)`), hỗ trợ tạm dừng, tiếp tục, hủy và thử lại tệp lỗi. Trên Android có thẻ tải xuống riêng với thanh tiến độ sọc chuyển động, tốc độ, số mục, dung lượng, nút tạm dừng/tiếp tục/hủy/thử lại và thông báo nền (Foreground Service).
- Hàng đợi được lưu bền vững trong SQLite; đóng cửa sổ quản lý hoặc khởi động lại PC/ứng dụng sẽ khôi phục tác vụ và kiểm tra lại nguồn trước khi tiếp tục. Android lưu hàng đợi xác nhận (`dlPendingAcks`) cục bộ để gửi lại ACK khi mất mạng ngay sau khi lưu xong, tránh tải lặp tệp đã hoàn tất. Không đồng bộ thao tác xóa.

### Kiểm thử 2.1.0

- Kiểm thử tự động .NET: 123/123 đạt (bao gồm 7 bài mới trong `PhoneDownloadTests`: chặn Locked/Thùng rác/đường dẫn ngoài kho, chặn khi khóa/xóa sau khi tạo tác vụ, thu hồi giữa chừng vô hiệu hóa tác vụ, ghi liên kết URI và chống sao lưu vòng lặp, bỏ qua bản trùng nội dung và cho tải lại sau khi xóa, tạm dừng/tiếp tục/khôi phục sau khởi động lại/thử lại lỗi/idempotent ACK, tách biệt nhiều thiết bị).
- Build thành công PC (`LocalVault.slnx` + bộ cài `LocalVault-Setup-v2.1.0`) và Android APK (`LocalVault-Sync-v2.1.0-debug.apk`, `versionName = 2.1.0`, `versionCode = 20100`).
- Chưa kiểm chứng thực tế trên thiết bị Xiaomi/Android vật lý cho: nhóm ảnh & video chung album `LocalVault` trong ứng dụng Thư viện Xiaomi, khóa màn hình lâu / ngắt Wi-Fi vật lý giữa video lớn và thao tác UI trực tiếp trên màn hình cảm ứng. Cần kiểm chứng các mục này trên máy thật trước khi phát hành rộng.

## Duyệt kho PC và tải từ điện thoại (v2.2.0)

### Quyền xem thư viện trên PC

- Trong **Đồng bộ điện thoại → Kết nối**, mỗi thiết bị có mục **Quyền xem thư viện** riêng, mặc định **Tắt** (kể cả thiết bị đã ghép nối từ các phiên bản trước).
- Hỗ trợ 3 chế độ: **Tắt**, **Toàn bộ thư viện thông thường** (bao gồm dữ liệu Google Takeout đã nhập, không gồm Thư mục khóa và Thùng rác) hoặc **Chỉ các album cụ thể** (chỉ liệt kê album thường).
- Quyền xem thư viện hoạt động độc lập với quyền sao lưu lên PC và tính năng PC chủ động gửi tệp về điện thoại (v2.1).
- Mọi API duyệt kho (`/browse/albums`, `/browse/items`, `/browse/thumb`, `/browse/preview`, `/browse/stream`, `/browse/download`) đều lọc theo quyền thiết bị trước khi phân trang, không bao giờ trả về tệp khóa, thùng rác, đường dẫn nội bộ hay dữ liệu ngoài phạm vi cấp phép.
- Khi thu hẹp hoặc tắt quyền, PC tăng số phiên bản quyền (`browsePermission.version`), hủy các luồng xem/phát đang mở, dừng các mục tải đang chờ thuộc tác vụ duyệt bị mất quyền; Android lập tức xóa bộ nhớ đệm ảnh thu nhỏ liên quan trong khi giữ nguyên các bản gốc đã lưu vào album `LocalVault`.

### Trải nghiệm Android và hàng đợi tải dùng chung

- Thanh điều hướng dưới gồm 4 mục: **Sao lưu · Thư viện · Thư mục · Lịch sử**. Mục **Thư viện** hiển thị tên PC, trạng thái kết nối và hướng dẫn theo ngữ cảnh khi chưa ghép nối, PC ngoại tuyến hoặc chưa bật quyền xem thư viện.
- Lưới ảnh/video sắp xếp theo ngày chụp (mới nhất trước), hỗ trợ bộ lọc **Tất cả · Album · Video · Yêu thích**, tìm theo tên tệp hoặc tên album, phân trang keyset, tải ảnh thu nhỏ theo vùng đang xem với bộ nhớ đệm RAM/đĩa giới hạn dung lượng và giữ vị trí cuộn khi quay lại.
- Chạm để mở trình xem toàn màn hình (`LibraryViewerActivity`): phóng to chụm/chạm đúp, vuốt chuyển ảnh, phát video qua LAN có thanh tua bằng `MediaDataSource` qua HTTPS đã ghim chứng chỉ. Xem trước không lưu bản gốc vào Thư viện Android.
- Nhấn giữ để chọn nhiều mục hoặc tải trực tiếp từ màn xem chi tiết. Phân biệt rõ trạng thái: **Chỉ có trên PC**, **Đã có trên điện thoại**, **Đang tải**, **Lỗi** và **Chưa kiểm tra** (khi quyền đọc ảnh hạn chế).
- Nhấn **Tải về điện thoại** hiển thị số mục cần tải, số đã có, dung lượng và đích **Album LocalVault** (`Pictures/LocalVault/`), xác nhận một lần cho cả lô. Dùng chung hoàn toàn hàng đợi tải xuống, đối chiếu SHA-256, MediaStore và lịch sử của v2.1; nếu PC và Android cùng yêu cầu một tệp cho cùng thiết bị, hệ thống gộp vào cùng một tác vụ mà không tạo bản trùng. Sau khi tải xong, hiển thị nút **Mở album LocalVault** và cập nhật trạng thái ngay.

### Kiểm thử 2.2.0

- Kiểm thử tự động .NET: **127/127** đạt (bao gồm 4 bài kiểm thử mới trong `PhoneBrowseTests`: mặc định tắt và chặn truy cập, kho thử lớn 240+ mục gồm Takeout/video/yêu thích/nhiều album + ẩn Locked/Thùng rác + phân trang keyset/tìm kiếm, tách biệt quyền giữa 2 thiết bị và thu hẹp quyền giữa chừng chặn mã mục cũ/hủy mục tải mất quyền, gộp hàng đợi tải PC + Android không trùng và chống sao lưu vòng lặp).
- Build thành công PC (`LocalVault.slnx` Release, `Version = 2.2.0`, `AssemblyVersion = 2.2.0.0`, `FileVersion = 2.2.0.0`) và Android APK (`android/build/outputs/apk/debug/android-debug.apk` / `publish/release/LocalVault-Sync-v2.2.0-debug.apk`, `versionName = 2.2.0`, `versionCode = 20200`).
- Chưa kiểm chứng thực tế trên điện thoại vật lý cho: tốc độ cuộn cảm ứng thực tế, thao tác phóng to/vuốt, tua video LAN dài trên phần cứng thật và nút mở album `LocalVault` trên trình xem Thư viện của từng hãng. Cần kiểm chứng các mục này trên máy thật trước khi phát hành rộng.
