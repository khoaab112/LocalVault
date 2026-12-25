# LocalVault v2.0.5 — Direct USB Backup & Unified Device Management

## 1. Nhiệm vụ

Hãy đọc và phân tích toàn bộ mã nguồn LocalVault hiện tại, bao gồm ứng dụng Windows và Android, để lập kế hoạch triển khai phiên bản v2.0.5.

Phiên bản này tập trung vào:

- Bổ sung sao lưu ảnh, video qua cáp USB trực tiếp.
- Hợp nhất quản lý thiết bị giữa USB và Wi-Fi.
- Hoàn thiện cơ chế nhận diện và xác thực thiết bị.
- Tự động sao lưu khi kết nối cáp.
- Khôi phục liên kết thiết bị sau khi reset hoặc cài lại ứng dụng.

Ở giai đoạn này chỉ nghiên cứu, phân tích và lập kế hoạch.
CHƯA triển khai code tính năng, chưa thay đổi kiến trúc, chưa commit.

Đọc các tài liệu dự án, mã nguồn và kiểm thử hiện tại trước khi đưa ra đề xuất. Không giả định tính năng đã tồn tại nếu chưa kiểm tra code.

## 2. Nguyên tắc kiến trúc

Một điện thoại chỉ có:

- Một hồ sơ thiết bị.
- Một định danh nội bộ phía PC.
- Một lịch sử sao lưu.
- Một cấu hình album.
- Một thư mục lưu trữ tương ứng.
- Một hệ thống quản lý quyền truy cập.
- Một cơ chế kiểm tra trùng lặp.
- Một trạng thái tiến trình sao lưu.

Có hai phương thức kết nối:

- Wi-Fi (hiện có).
- USB trực tiếp (bổ sung).

USB và Wi-Fi phải sử dụng chung hệ thống nghiệp vụ sao lưu.

Không tạo hai hệ thống đồng bộ độc lập.
Không tạo hai hồ sơ cho cùng một điện thoại chỉ vì thay đổi phương thức kết nối.
Không làm ảnh hưởng đến chức năng Wi-Fi hiện tại.

## 3. Nghiên cứu kết nối USB trực tiếp

Ưu tiên nghiên cứu Android Open Accessory (AOA) kết hợp với giải pháp giao tiếp USB phù hợp trên Windows.

Yêu cầu:

- Giao tiếp trực tiếp giữa LocalVault PC và LocalVault Sync Android.
- Không phụ thuộc Internet.
- Không phụ thuộc Wi-Fi.
- Không yêu cầu USB Tethering.
- Không yêu cầu USB Debugging.
- Không yêu cầu ADB.
- Không yêu cầu root điện thoại.
- Không sử dụng MTP làm phương thức sao lưu chính.
- Không cần dịch vụ cloud hoặc server bên ngoài.
- Tiếp tục sử dụng ứng dụng LocalVault Sync trên Android.

Phải nghiên cứu và đánh giá:

- Khả năng hỗ trợ AOA trên Android 10 trở lên.
- Khả năng tương thích Windows 10/11 x64.
- Khả năng sử dụng WinUSB, libusb hoặc giải pháp phù hợp hơn.
- Yêu cầu driver và quyền quản trị.
- Khả năng đóng gói driver khi phát hành.
- Ảnh hưởng tới MTP, ADB và chức năng USB thông thường.
- Khả năng nhận diện nhiều điện thoại cùng lúc.
- Khả năng tự khởi động ứng dụng khi kết nối USB.
- Khả năng hoạt động khi điện thoại khóa màn hình.
- Khả năng vừa sạc vừa sao lưu.
- Khả năng tương thích với Xiaomi, Samsung, Oppo và các hãng khác.
- Khả năng truyền tệp dung lượng lớn trên 4 GB.
- Khả năng tái sử dụng giao thức truyền dữ liệu hiện tại.
- Các giới hạn thực tế của Android và Windows.

Không tự động thay thế driver hệ thống hoặc làm mất chức năng USB thông thường của người dùng.

Nếu tồn tại giới hạn kỹ thuật, phải báo cáo rõ nguyên nhân, mức độ ảnh hưởng và phương án xử lý.

Không tự ý chuyển sang USB Tethering, ADB hoặc MTP để thay thế yêu cầu USB trực tiếp.

## 4. Hợp nhất định danh thiết bị

Kiểm tra cơ chế hiện tại trong DeviceIdentity.java, PhoneHost.cs và các thành phần liên quan.

Thiết kế cơ chế nhận diện nhiều lớp, ưu tiên tái sử dụng những gì đã có:

### 4.1. Vault Device ID

- Mã định danh hồ sơ ổn định do PC quản lý.
- Không phụ thuộc tên thiết bị.
- Không phụ thuộc địa chỉ IP.
- Không phụ thuộc cổng USB hoặc dây cáp.
- Không phụ thuộc phương thức kết nối.
- Giữ nguyên khi khôi phục liên kết được người dùng xác nhận.

### 4.2. Android Device Key

- Tận dụng Android ID đã được băm nếu phù hợp.
- Có phương án dự phòng khi Android ID không khả dụng.
- Không sử dụng tên máy hoặc model làm định danh duy nhất.
- Không phụ thuộc IMEI, Serial Number hoặc MAC Address.
- Đánh giá ảnh hưởng khi thay đổi khóa ký APK và Android user profile.

### 4.3. Xác thực thiết bị

- Mỗi thiết bị phải có thông tin xác thực riêng.
- Chỉ thiết bị được PC chấp nhận mới được sao lưu.
- Xác thực hai chiều giữa PC và Android.
- Không tin tưởng một thiết bị chỉ vì Device ID trùng khớp.
- Không tin tưởng kết nối chỉ vì được cắm bằng dây USB.
- Không truyền token bí mật dưới dạng văn bản thuần trên USB.
- Có cơ chế thu hồi, thay mới thông tin xác thực.
- Thu hồi quyền phải có hiệu lực với cả USB và Wi-Fi.
- Không ghi token hoặc thông tin nhạy cảm vào log.

Đánh giá khả năng tái sử dụng hệ thống xác thực hiện tại và đề xuất thay đổi tối thiểu cần thiết.

## 5. Xử lý thiết bị trùng tên

Phải hỗ trợ nhiều điện thoại có cùng:

- Tên thiết bị.
- Hãng sản xuất.
- Model.
- Phiên bản Android.

Ví dụ:

Xiaomi 14 Pro · A82F-913B
Xiaomi 14 Pro · B71C-285D
Xiaomi 14 Pro · F39A-716E

Yêu cầu:

- Hiển thị mã nhận diện ngắn để phân biệt.
- Dùng định danh đầy đủ trong hệ thống.
- Xử lý trường hợp mã hiển thị ngắn bị trùng.
- Cho phép đặt biệt danh riêng trên PC.
- Đổi tên không tạo thiết bị mới.
- Không gộp nhầm lịch sử, album hoặc dữ liệu giữa các thiết bị.
- Không dùng tên thiết bị làm khóa database hoặc căn cứ duy nhất để xác định thư mục lưu trữ.

## 6. Khôi phục thiết bị sau khi reset

Phân biệt các trường hợp:

- Khởi động lại điện thoại.
- Đổi tên điện thoại.
- Thay đổi cổng USB.
- Cập nhật ứng dụng.
- Xóa dữ liệu ứng dụng.
- Gỡ và cài lại ứng dụng.
- Khôi phục cài đặt gốc.
- Thay đổi Android ID.
- Thay đổi khóa ký APK.
- Chuyển sang điện thoại mới.
- Khôi phục dữ liệu ứng dụng từ bản backup.

Khi không còn thông tin xác thực hợp lệ, PC phải cho phép:

1. Tạo hồ sơ thiết bị mới.
2. Khôi phục liên kết với hồ sơ đã lưu.
3. Từ chối kết nối.

Khi người dùng xác nhận khôi phục:

- Giữ nguyên Vault Device ID.
- Giữ nguyên dữ liệu đã sao lưu.
- Giữ nguyên lịch sử.
- Giữ nguyên cấu hình còn phù hợp.
- Kiểm tra lại album và đường dẫn nguồn.
- Thu hồi thông tin xác thực cũ.
- Cấp thông tin xác thực mới.
- Quét lại dữ liệu và kiểm tra trùng lặp.
- Không tự động sao lưu lại toàn bộ nếu nội dung đã tồn tại.

Tuyệt đối không tự động gộp thiết bị dựa trên tên, model hoặc thông tin tương đồng.

## 7. Quy trình kết nối lần đầu

### Trường hợp A — Thiết bị chưa từng ghép nối

1. Người dùng cài LocalVault Sync.
2. Cắm cáp USB vào PC.
3. PC phát hiện điện thoại.
4. Android yêu cầu quyền USB và quyền truy cập dữ liệu cần thiết.
5. Hai ứng dụng thực hiện ghép nối trực tiếp.
6. PC hiển thị yêu cầu chấp nhận thiết bị.
7. Người dùng xác nhận và chọn album.
8. Hai bên lưu thông tin xác thực.
9. Bắt đầu sao lưu.

Không bắt buộc sử dụng QR hoặc Wi-Fi để ghép nối lần đầu qua USB.

### Trường hợp B — Thiết bị đã ghép nối qua Wi-Fi

- Tự động xác thực bằng thông tin đã lưu.
- Không yêu cầu quét lại QR.
- Không tạo hồ sơ mới.
- Không yêu cầu PC chấp nhận lại nếu quyền vẫn hợp lệ.
- Chỉ yêu cầu quyền USB của hệ điều hành nếu cần.

### Trường hợp C — Thiết bị đã ghép nối qua USB

- Cho phép sử dụng Wi-Fi với cùng hồ sơ và quan hệ tin cậy.
- Không tạo thêm thiết bị.
- Không yêu cầu ghép nối lại nếu hai bên vẫn xác thực được nhau.

## 8. Tự động sao lưu khi cắm cáp

Đây là tính năng trọng tâm của v2.0.5.

Sau lần ghép nối và cấp quyền đầu tiên, mục tiêu trải nghiệm là:

Cắm cáp → Tự nhận diện → Tự xác thực → Tự kiểm tra dữ liệu mới → Tự sao lưu → Hoàn tất.

Người dùng không cần:

- Chủ động mở giao diện ứng dụng Android.
- Quét lại QR.
- Chấp nhận lại thiết bị trên PC.
- Chọn lại album.
- Nhấn nút đồng bộ mỗi lần.

### Phía Android

Nghiên cứu:

- USB_ACCESSORY_ATTACHED.
- USB_ACCESSORY_DETACHED.
- Intent filter.
- USB accessory permission.
- Foreground Service.
- Giới hạn chạy nền của từng phiên bản Android.
- Doze và Battery Optimization.
- Giới hạn tự khởi động trên ROM tùy chỉnh.
- Trạng thái ứng dụng bị vuốt khỏi danh sách gần đây.
- Trạng thái ứng dụng bị Force Stop.
- Trường hợp điện thoại đang khóa.
- Trường hợp điện thoại vừa khởi động lại.

Không duy trì tiến trình chạy nền liên tục khi không cần thiết.
Không polling USB liên tục gây hao pin.

### Phía Windows

- Tự phát hiện sự kiện kết nối và ngắt USB.
- Ưu tiên event-driven thay vì polling liên tục.
- Hoạt động khi LocalVault đang thu nhỏ xuống system tray.
- Tận dụng tùy chọn khởi động cùng Windows hiện có.
- Đánh giá nhu cầu tiến trình nền khi người dùng đóng giao diện.
- Không tự cài Windows Service nếu chưa chứng minh sự cần thiết.

Phân biệt rõ những trường hợp có thể tự động hoàn toàn và những trường hợp hệ điều hành bắt buộc người dùng xác nhận.

## 9. Quản lý đồng thời USB và Wi-Fi

Thiết kế cơ chế quản lý kết nối chung.

Các chế độ:

- Tự động, ưu tiên USB (mặc định).
- Chỉ sử dụng Wi-Fi.
- Chỉ sử dụng USB.

Các tình huống cần xử lý:

| Tình huống | Hành vi mong muốn |
|---|---|
| Chỉ có Wi-Fi | Sử dụng Wi-Fi |
| Chỉ có USB | Sử dụng USB |
| Có cả hai | Ưu tiên USB |
| Đang truyền Wi-Fi và cắm USB | Chuyển tại điểm an toàn |
| Đang truyền USB và rút cáp | Tiếp tục qua Wi-Fi nếu được phép |
| Mất cả hai kết nối | Giữ tiến trình và chờ |
| Cắm lại cáp | Tiếp tục phiên sao lưu |
| Thiết bị bị thu hồi quyền | Dừng tất cả kết nối |
| Người dùng đã tạm dừng | Không tự ý tiếp tục |

Yêu cầu:

- Không truyền cùng một tệp hai lần.
- Không tạo hai phiên ghi đồng thời cho cùng một thiết bị và tệp.
- Không làm hỏng dữ liệu khi chuyển kết nối.
- Không reset tiến trình không cần thiết.
- Không chuyển đổi qua lại liên tục khi kết nối chập chờn.
- Có cơ chế quản lý session, cancellation và reconnect rõ ràng.
- Tách trạng thái kết nối khỏi trạng thái công việc sao lưu.

## 10. Toàn vẹn và an toàn dữ liệu

Tận dụng các cơ chế hiện có:

- SHA-256.
- Truyền dữ liệu theo chunk.
- Resume.
- Staging.
- Kiểm tra dữ liệu trùng lặp.
- Lịch sử sao lưu.
- Quản lý metadata.
- Database hiện tại.

Yêu cầu:

- Chỉ truyền dữ liệu mới hoặc đã thay đổi khi có thể xác định an toàn.
- Kiểm tra trùng lặp chung giữa USB và Wi-Fi.
- Giữ nguyên chất lượng ảnh và video gốc.
- Giữ EXIF, GPS, ngày chụp và metadata có sẵn.
- Không tự động xóa bất kỳ dữ liệu nào trên điện thoại.
- Không tự ý xóa hoặc ghi đè bản sao lưu đã tồn tại.
- Không thay đổi chính sách xử lý ảnh trùng hiện tại nếu chưa được yêu cầu.
- Phân biệt tệp đã sao lưu với các ảnh trùng cần người dùng xem xét.
- Chỉ đánh dấu hoàn thành sau khi xác minh dữ liệu thành công.
- Không đưa tệp đang truyền dở vào thư viện chính.
- Hỗ trợ tiếp tục từ phần dữ liệu đã được xác minh.
- Xử lý trường hợp tệp nguồn bị thay đổi trong khi truyền.
- Xử lý ổ cứng đầy, mất kết nối ổ cứng và mất điện.

Ví dụ nghiệm thu:

Hôm nay sao lưu 10.000 ảnh qua USB.
Ngày mai điện thoại có thêm 20 ảnh mới.
Khi kết nối Wi-Fi, hệ thống chỉ nhập thêm 20 ảnh mới nếu dữ liệu cũ không thay đổi và vẫn đầy đủ.

## 11. UI/UX

Giữ nguyên phong cách thiết kế hiện tại của LocalVault.

Không tạo một trang quản lý thiết bị USB độc lập nếu có thể tích hợp vào trang Đồng bộ điện thoại hiện tại.

### Danh sách thiết bị

Mỗi thiết bị hiển thị:

- Tên hoặc biệt danh.
- Model.
- Mã nhận diện ngắn.
- Trạng thái kết nối.
- Wi-Fi khả dụng hay không.
- USB khả dụng hay không.
- Phương thức đang sử dụng.
- Trạng thái sao lưu.
- Số lượng ảnh và video đã sao lưu.
- Tổng dung lượng.
- Thời gian sao lưu gần nhất.

### Cài đặt từng thiết bị

- Cho phép kết nối Wi-Fi.
- Cho phép kết nối USB.
- Chế độ ưu tiên kết nối.
- Tự động sao lưu khi cắm USB.
- Tự động tiếp tục phiên dang dở.
- Cho phép chuyển sang Wi-Fi khi rút cáp.
- Thông báo khi hoàn tất.
- Đổi biệt danh.
- Khôi phục liên kết.
- Thu hồi quyền truy cập.

### Khi đang truyền

- Phương thức kết nối đang sử dụng.
- Tiến trình tổng.
- Số lượng tệp hoàn thành và còn lại.
- Dung lượng đã truyền.
- Tốc độ thực tế.
- Thời gian còn lại dự kiến.
- Tạm dừng, tiếp tục, dừng.
- Trạng thái mất kết nối hoặc chuyển phương thức.

### Lịch sử sao lưu

Sử dụng chung lịch sử hiện tại và bổ sung thông tin phương thức truyền USB/Wi-Fi nếu cần.

Một phiên có chuyển đổi phương thức kết nối không được tạo các bản ghi hoàn thành trùng lặp.

Không thiết kế lại toàn bộ giao diện ngoài phạm vi tính năng.

## 12. Hiệu năng và tài nguyên

LocalVault phải phù hợp với thư viện lớn và ổ HDD.

Đánh giá các kịch bản:

- 10.000 tệp.
- 100.000 tệp.
- 500.000 tệp.
- Video trên 4 GB.
- Thư viện hàng trăm GB.
- Nhiều thiết bị đồng thời.
- USB 2.0 và USB 3.x.
- Ổ đích HDD, SSD và ổ cứng di động.

Yêu cầu:

- Truyền dạng stream, không load toàn bộ tệp vào RAM.
- Giới hạn bộ đệm và số tác vụ đồng thời.
- Không block UI thread.
- Không đọc lại hash toàn bộ thư viện mỗi lần cắm cáp nếu không cần thiết.
- Hạn chế ghi đĩa ngẫu nhiên trên HDD.
- Không tạo thumbnail hoặc index quá mức trong lúc sao lưu.
- Không thực hiện truy vấn database lặp lại không cần thiết.
- Không rò rỉ bộ nhớ, USB handle, file handle hoặc background task.
- Không để staging và log tăng dung lượng vô hạn.
- Có cơ chế backpressure khi ổ đích ghi chậm hơn tốc độ nhận.

Đề xuất các chỉ số benchmark thực tế để nghiệm thu.
Không đưa ra số liệu hiệu năng giả định dưới dạng kết quả đã đo.

## 13. Bảo mật

- Chỉ cho phép thiết bị đã được xác thực.
- Xác thực cả PC và điện thoại.
- Không tự động cung cấp dữ liệu cho PC lạ khi cắm cáp.
- Không cho phép giả mạo thiết bị chỉ bằng Device ID, tên hoặc model.
- Bảo vệ thông tin xác thực khi lưu trữ và truyền tải.
- Kiểm tra tính hợp lệ của dữ liệu nhận qua USB.
- Giới hạn kích thước message, chunk và dữ liệu khai báo.
- Ngăn path traversal và ghi tệp ngoài kho được phép.
- Không mở thêm cổng mạng không cần thiết.
- Không gửi dữ liệu ra bên ngoài.
- Không thêm telemetry hoặc dịch vụ cloud.
- Không yêu cầu quyền Android vượt quá nhu cầu tính năng.

## 14. Tương thích ngược

Bắt buộc bảo toàn:

- Dữ liệu LocalVault hiện tại.
- Database hiện tại.
- Thiết bị đã ghép nối.
- Token còn hợp lệ.
- Album đã chọn.
- Lịch sử sao lưu.
- Tiến trình dang dở.
- Chức năng Wi-Fi hiện tại.
- Các cài đặt người dùng.
- Các tính năng không liên quan.

Nếu cần migration database:

- Phân tích thay đổi cụ thể.
- Có backup và transaction phù hợp.
- Có phương án xử lý migration thất bại.
- Không yêu cầu người dùng tạo lại kho.
- Không yêu cầu ghép nối lại toàn bộ thiết bị nếu không cần thiết.

Đánh giá tương thích giữa:

- PC cũ và Android mới.
- PC mới và Android cũ.
- PC mới và Android mới.

Kiểm tra chiến lược ký APK để tránh làm mất dữ liệu hoặc định danh khi cập nhật.

## 15. Proof of Concept bắt buộc

Trước khi triển khai toàn bộ tính năng ở giai đoạn sau, phải có kế hoạch thử nghiệm kỹ thuật USB độc lập.

Các tiêu chí cần chứng minh:

1. PC nhận diện điện thoại hỗ trợ AOA.
2. Android nhận diện LocalVault PC.
3. Truyền dữ liệu hai chiều qua USB trực tiếp.
4. Hoạt động khi tắt Wi-Fi và dữ liệu di động.
5. Không bật USB Debugging.
6. Không sử dụng ADB hoặc USB Tethering.
7. Xác thực bằng hồ sơ thiết bị đã ghép nối.
8. Truyền thành công ảnh gốc và xác minh SHA-256.
9. Truyền thành công video dung lượng lớn.
10. Rút cáp đột ngột không làm hỏng dữ liệu.
11. Cắm lại có thể tiếp tục phiên trước.
12. Android tự kích hoạt khi chưa mở giao diện app.
13. Kiểm tra khi điện thoại khóa màn hình.
14. Kiểm tra sau khi khởi động lại cả PC và điện thoại.
15. Kiểm tra chức năng MTP thông thường sau khi ngắt kết nối.
16. Kiểm tra yêu cầu driver trên máy Windows sạch.

Phải phân biệt rõ:

- Đã kiểm thử trên thiết bị thật.
- Đã kiểm thử mô phỏng.
- Đã xác minh bằng tài liệu.
- Chưa thể xác minh.

Không coi việc build thành công là bằng chứng USB hoạt động thực tế.

Đặc biệt ưu tiên kiểm thử trên Xiaomi 14 Pro nếu thiết bị khả dụng.

## 16. Kế hoạch triển khai theo giai đoạn

Đề xuất phân chia:

Phase 0 — Audit mã nguồn và nghiên cứu khả thi.
Phase 1 — Proof of Concept USB trực tiếp.
Phase 2 — Chuẩn hóa định danh và xác thực thiết bị.
Phase 3 — Tách lớp giao tiếp khỏi nghiệp vụ sao lưu.
Phase 4 — Tích hợp USB vào hệ thống sao lưu hiện tại.
Phase 5 — Tự động nhận diện và đồng bộ khi cắm cáp.
Phase 6 — Quản lý chuyển đổi USB/Wi-Fi.
Phase 7 — UI/UX và lịch sử sao lưu.
Phase 8 — Kiểm thử, bảo mật và tối ưu hiệu năng.
Phase 9 — Migration, đóng gói và nghiệm thu v2.0.5.

Có thể điều chỉnh thứ tự sau khi nghiên cứu code nếu có lý do kỹ thuật hợp lý.

Mỗi Phase phải có:

- Mục tiêu.
- Phạm vi.
- File/module dự kiến thay đổi.
- Thành phần có thể tái sử dụng.
- Thành phần cần xây dựng mới.
- Phụ thuộc.
- Rủi ro.
- Tiêu chí nghiệm thu.
- Phương án rollback.
- Ước lượng độ phức tạp.

Đặt điều kiện Go/No-Go sau Proof of Concept trước khi đầu tư triển khai toàn bộ.

## 17. Kết quả đầu ra của nhiệm vụ lập kế hoạch

Tạo tài liệu tại thư mục gốc dự án:

LOCALVAULT_V2.0.5_PLAN.md

Nội dung tối thiểu:

1. Tổng quan phiên bản.
2. Phân tích kiến trúc và mã nguồn hiện tại.
3. Danh sách tính năng đã có, còn thiếu và cần sửa.
4. Báo cáo khả thi USB trực tiếp.
5. So sánh các giải pháp kỹ thuật và lựa chọn đề xuất.
6. Kiến trúc tổng thể đề xuất.
7. Sơ đồ luồng kết nối và truyền dữ liệu.
8. Thiết kế định danh và xác thực thiết bị.
9. Thiết kế quản lý trạng thái kết nối.
10. Thay đổi database và migration dự kiến.
11. Thiết kế UI/UX.
12. Danh sách file/module dự kiến tác động.
13. Kế hoạch triển khai từng Phase.
14. Checklist công việc dạng Markdown checkbox.
15. Test matrix và tiêu chí nghiệm thu.
16. Rủi ro về bảo mật, hiệu năng và phần cứng.
17. Kế hoạch rollback.
18. Các vấn đề cần xác minh trên thiết bị thật.
19. Nguồn tài liệu kỹ thuật chính thức đã tham khảo.
20. Kết luận về tính khả thi và đề xuất phạm vi v2.0.5.

Sử dụng Mermaid cho sơ đồ kiến trúc và luồng trạng thái khi cần.

## 18. Quy tắc làm việc

- Đọc code trước khi kết luận.
- Ưu tiên tài liệu kỹ thuật chính thức.
- Không tự ý mở rộng phạm vi dự án.
- Không viết lại những thành phần đang hoạt động tốt.
- Không áp dụng kiến trúc phức tạp nếu không cần thiết.
- Không đánh đổi an toàn dữ liệu để lấy tốc độ.
- Không xóa dữ liệu hoặc file hiện có.
- Không thay đổi version thực tế trong giai đoạn lập kế hoạch.
- Không sửa mã nguồn tính năng trong nhiệm vụ này.
- Không commit hoặc push Git.
- Không tuyên bố hoàn thành những nội dung chưa kiểm chứng.
- Chủ động chỉ ra những yêu cầu bất khả thi hoặc có rủi ro dài hạn.
- Nếu hệ thống cung cấp thông tin quota và quota còn 10% trở xuống, phải thông báo ngay, lưu tiến độ và tạo nội dung bàn giao đầy đủ cho agent khác.

Sau khi hoàn thành tài liệu, báo cáo ngắn gọn bằng tiếng Việt:

- Khả năng triển khai thực tế.
- Mức độ tái sử dụng code hiện tại.
- Những khó khăn kỹ thuật lớn nhất.
- Những vấn đề bắt buộc phải thử nghiệm trên điện thoại thật.
- Kiến trúc được đề xuất.
- Thứ tự triển khai phù hợp.

DỪNG sau khi hoàn thành bản kế hoạch để tôi xem xét trước khi triển khai code.

## 19. Điều chỉnh phạm vi đã duyệt — 24/12/2026

Kết quả PoC AOA trên Xiaomi 14 Pro / Windows chưa thỏa điều kiện không USB Debugging. Người dùng đồng ý thử MTP/WPD để đạt mục tiêu thực tế: thêm phương thức USB bên cạnh Wi-Fi trong LocalVault Sync, cắm cáp là tự nhận diện và sao lưu hồ sơ đã liên kết khi hệ điều hành cấp quyền truy cập. Điều chỉnh này thay thế yêu cầu loại trừ MTP và yêu cầu bắt buộc hai app truyền trực tiếp qua AOA; các yêu cầu dùng chung nghiệp vụ, không xóa nguồn, an toàn dữ liệu, không thay driver, không dùng ADB/tethering khi sao lưu và tương thích ngược vẫn giữ nguyên. APK phát triển có thể cài tạm qua ADB theo yêu cầu người dùng; tắt USB Debugging trước thử kết nối. Không cam kết xác thực hai chiều, resume giữa tệp hoặc chạy khi khóa nếu chưa kiểm chứng được trên MTP. Triển khai PoC đọc tệp độc lập trước, sau đó mới tích hợp theo cổng Go/No-Go điều chỉnh trong PLAN.

## 20. Tiến độ triển khai dev - 24/12/2026

Đã có mã tích hợp Android + Windows theo MTP/WPD, build cả hai thành công, test descriptor và import/dedup tới kho thử đạt. Bản thử và các giới hạn ghi tại PLAN mục 12.3; chưa cài APK lên thiết bị thật và chưa nghiệm thu end-to-end. Tiếp tục bằng kiểm thử kho riêng, không nâng version, không dùng ADB cho sao lưu, không bật tự động với hồ sơ chưa được người dùng xác nhận. Không sử dụng kho thật cho bài thử gián đoạn/khôi phục.

## 21. Yêu cầu đã chỉnh: USB và Wi-Fi ghép độc lập
Thay thế thiết kế descriptor phụ thuộc LAN trong mục 20. USB không yêu cầu QR Wi-Fi, token LAN, hoặc kết nối mạng. Hồ sơ USB mới, album chung và lịch sử dùng chung; QR Wi-Fi về sau liên kết lại đúng DeviceKey. PC xác nhận fingerprint USB và giữ binding. Xem PLAN 12.4 cho chi tiết build/test, giới hạn và bước triển khai mới.

## 22. Điều khiển USB hai chiều
PoC xác minh WPD create-only tệp phản hồi thành công, update in-place không đáng tin cậy. Đã tích hợp mailbox có chữ ký hai phía, xác nhận fingerprint, ack/phiên bản cấu hình, đọc/ghi giới hạn tệp điều khiển, không tác động media. Android cần SAF đúng thư mục Download/LocalVault một lần. Xem PLAN 12.6, chỉ kiểm thử tích hợp cuối, chưa xác nhận Android SAF và tiến độ giữa tệp lớn live.

## 23. Sửa lỗi catalog sau khi liên kết USB
Kho thử ghi liên kết USB thành công nhưng catalog WPD gián đoạn COMException, 0 album. Đã bổ sung catalog MediaStore ký qua marker, WPD fallback chống lỗi metadata, giữ selection, kiểm tra album không đọc được tệp, ghi HRESULT. PC và APK đã build, 21/21 test đạt, APK chữ ký khớp; dùng updater hiện có để triển khai một lượt. Chưa xác nhận album/backup live sau sửa. Xem PLAN 12.7; không yêu cầu ghép Wi-Fi, không dùng ADB để sao lưu.
