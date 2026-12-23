# Prompt triển khai LocalVault v2 — Sao lưu từ Android qua mạng LAN

Hãy phát triển tính năng sao lưu ảnh và video từ Android vào LocalVault trên Windows qua mạng nội bộ. Tích hợp vào dự án hiện có và xây dựng ứng dụng Android đồng hành có tên dự kiến **LocalVault Sync**.

Trước khi sửa mã, đọc README.md, ARCHITECTURE.md, PROJECT_PROMPT.md và kiểm tra mã nguồn hiện tại, đặc biệt là luồng nhập, chống trùng, quản lý kho, Live Photo và khôi phục sau gián đoạn. Nêu ngắn gọn kế hoạch, sau đó triển khai theo từng giai đoạn có thể kiểm thử. Giữ tương thích với kho hiện có và bảo toàn các thay đổi đang làm trong dự án.

## 1. Trải nghiệm đã chốt

**Sau khi ghép nối lần đầu, người dùng chỉ cần mở LocalVault trên PC và LocalVault Sync trên Android. Khi hai ứng dụng kết nối được qua LAN, quá trình sao lưu phải tự bắt đầu.**

- Mở ứng dụng nào trước cũng được. Không yêu cầu nhấn “Nhận sao lưu”, “Sao lưu ngay”, nhập IP, quét lại QR hay xác nhận lại mỗi phiên.
- PC không cần bật 24/24. Mặc định ứng dụng không tự khởi động cùng Windows. Không yêu cầu chạy nền thường trực trên Android.
- Hoạt động khi mạng LAN không có Internet. Không phụ thuộc tài khoản trực tuyến, máy chủ trung gian hay dịch vụ lưu trữ đám mây.
- Sao lưu một chiều từ Android sang PC. Giữ nguyên chất lượng, nội dung tệp gốc và metadata. Xóa tệp trên điện thoại không làm mất bản đã lưu trong kho. Xóa trên PC không xóa tệp trên điện thoại.
- **Một thư viện chung, một dòng thời gian.** Ảnh từ mọi điện thoại, Google Takeout và nhập thủ công cùng dùng cấu trúc lưu trữ hiện có. Không tạo thư viện hay thư mục riêng theo thiết bị. Chỉ lưu quan hệ nguồn trong cơ sở dữ liệu để đối chiếu.

## 2. Kết nối và quyền quản lý

### Lần đầu

1. Người dùng mở mục “Đồng bộ điện thoại” trên PC và chọn thêm thiết bị. PC hiển thị QR ghép nối dùng một lần, có thời hạn.
2. Android quét QR và gửi yêu cầu. Người dùng xác nhận trên PC. Chỉ PC có quyền cấp, từ chối hoặc thu hồi kết nối vào kho.
3. Android xin quyền đọc các ảnh, video cần thiết và gửi danh sách album được phép truy cập. Người dùng chọn album trên PC hoặc Android.
4. PC lưu thiết lập và trả lại cấu hình đã xác nhận cho Android. Quá trình sao lưu tự bắt đầu ngay khi có đủ quyền và album đã chọn.

### Các lần sau

- Hai ứng dụng tự tìm lại nhau trong LAN kể cả khi IP thay đổi. Xác thực đúng kho và thiết bị bằng thông tin ghép nối đã lưu. Không dùng riêng tên máy, model hoặc địa chỉ IP làm danh tính.
- Đồng bộ thiết lập trước khi đối chiếu tệp. Tiếp tục phiên dở dang và sao lưu tệp mới. Khi hoàn tất, theo dõi thay đổi trong lúc hai ứng dụng còn hoạt động và quét bù khi quay lại ứng dụng.
- Nếu mất Wi-Fi, PC tắt hoặc ổ chứa kho bị ngắt, lưu tiến độ và tự thử lại khi đủ điều kiện. Nếu người dùng chủ động tạm dừng, giữ trạng thái đó cho tới khi họ chọn tiếp tục.
- Mã hóa đường truyền, xác thực hai phía bằng thư viện tiêu chuẩn. Khi PC thu hồi quyền, ngắt phiên đang chạy và từ chối kết nối lại cho đến khi ghép nối mới. Android chỉ được gửi tệp, quản lý cấu hình và xem trạng thái của chính thiết bị mình trong phạm vi được cấp. Không cho điện thoại duyệt toàn kho, xóa tệp hoặc chỉ định đường dẫn ghi trên PC.

## 3. Album và khôi phục sau khi cài lại Android

- Cả hai ứng dụng đều cho phép chọn hoặc bỏ chọn từng album nguồn, ví dụ Camera, Screenshots, Zalo, Download. Hiển thị số tệp, dung lượng và trạng thái sao lưu. Bỏ chọn chỉ dừng sao lưu album đó, giữ nguyên dữ liệu đã nhập.
- PC lưu cấu hình chính theo từng thiết bị trong kho. Android giữ bản cục bộ. Dùng phiên bản cấu hình để tránh ghi đè thay đổi mới bằng bản cũ. Nếu có xung đột trên cùng album, PC quyết định. Không để cấu hình trống sau khi cài lại làm mất thiết lập cũ.
- Sau khi cài lại Android, người dùng ghép nối lại. Trên PC cho chọn “Khôi phục từ thiết bị đã lưu” hoặc “Thiết lập như thiết bị mới”. Hiển thị tên thiết bị, lần sao lưu gần nhất, số tệp và dung lượng để nhận biết.
- Khi PC xác nhận khôi phục, cấp thông tin xác thực mới, vô hiệu hóa thông tin cũ, khôi phục cấu hình album và sử dụng lại lịch sử nếu dữ liệu trên PC còn nguyên. Android vẫn phải xin lại quyền hệ điều hành. Đối chiếu lại album nếu ID thay đổi và chỉ hỏi người dùng khi không thể xác định chắc chắn.
- Cấu hình và lịch sử đi cùng kho trên ổ di động. Nếu đổi máy Windows, giữ lịch sử và thiết lập, xử lý việc xác thực lại an toàn khi cần.

## 4. Sao lưu tăng dần và bảo toàn dữ liệu

- PC lưu bền vững danh sách thiết bị, album, lựa chọn, lịch sử từng tệp, phiên sao lưu và tiến độ truyền. Một tệp vật lý có thể liên kết với nhiều thiết bị hoặc album. Không phụ thuộc hoàn toàn vào bộ nhớ của ứng dụng Android.
- Đối chiếu danh sách theo lô. Dùng ID nguồn, kích thước, thời gian sửa đổi và lịch sử để giảm công việc khi quét lại. Xử lý được tệp đổi tên, đổi album, cùng tên nhưng khác nội dung và ID thay đổi sau khi cài lại. Không kết luận hai tệp giống nhau chỉ dựa vào tên hoặc kích thước.
- Tái sử dụng cơ chế chống trùng toàn kho, kể cả dữ liệu Google Takeout. Xác nhận bằng SHA-256 đầy đủ khi xác định trùng nội dung. Tránh đọc lại toàn bộ thư viện và truyền lại dữ liệu cũ mỗi phiên. Nếu tệp đã có, xác minh bản lưu phù hợp và ghi nhận nguồn mới.
- Truyền theo từng phần, ghi vào vùng tạm của đúng kho và tiếp tục từ phần đã xác nhận sau gián đoạn. Nếu tệp nguồn thay đổi giữa phiên, không ghép các phần của hai phiên bản khác nhau.
- Chỉ báo thành công cho Android sau khi đã kiểm tra đủ dung lượng, kích thước, SHA-256, lưu tệp gốc và cập nhật cơ sở dữ liệu thành công. Nếu mất phản hồi cuối, lần thử lại phải nhận diện tệp đã lưu, tránh tạo bản sao.
- Phân biệt tệp đã lưu, tệp bị người dùng chủ động xóa trên PC và tệp thất lạc hoặc hỏng. Không tự đưa lại tệp đã chủ động xóa. Cho phép người dùng yêu cầu sao lưu lại. Có phương án phục hồi tệp thiếu hoặc hỏng từ điện thoại.
- Giữ nguyên ảnh động có MP4 nhúng và hỗ trợ cặp ảnh/video rời đến khác phiên. Không ghép chỉ dựa vào tiền tố MVIMG_ hay thời gian gần nhau. Chỉ bỏ bản video rời khi đã xác minh nội dung trùng đoạn nhúng và bản lưu an toàn. Cập nhật lịch sử, đường dẫn và thumbnail sau khi ghép.
- Ưu tiên lưu bản gốc. Tách tạo thumbnail và xử lý AI khỏi đường truyền, giới hạn công việc đồng thời để tránh quá tải HDD di động.

## 5. Giao diện và chạy nền

**PC** có màn hình quản lý thiết bị, ghép nối QR, trạng thái trực tuyến, album, thời điểm sao lưu gần nhất, tiến độ, tốc độ, dung lượng trống, lịch sử lỗi và thu hồi quyền.

**Android** có màn hình đơn giản hiển thị kho đã kết nối, trạng thái tìm PC, số tệp và số byte đã truyền, tốc độ, thời gian còn lại ước tính, album đã chọn và lịch sử của máy. Cả hai phía có nút Tạm dừng, Tiếp tục và Quét lại.

Phân biệt rõ “Đang tìm PC”, “Chờ kết nối”, “Đang đối chiếu”, “Đang sao lưu”, “Đã tạm dừng”, “Còn tệp lỗi” và “Đã sao lưu tất cả”. Không báo hoàn tất toàn bộ khi còn tệp lỗi hoặc chưa được cấp quyền đọc đầy đủ.

| Tùy chọn | Mặc định |
|---|---|
| Tự đồng bộ khi hai ứng dụng đang mở | Bật |
| Tự tiếp tục sau mất kết nối | Bật |
| Khởi động cùng Windows | Tắt |
| PC tiếp tục chạy dưới khay hệ thống khi đóng cửa sổ | Tắt |
| Android tự tìm PC khi chạy nền | Tắt |
| Android tiếp tục phiên đang truyền khi tắt màn hình | Bật khi hệ điều hành cho phép |
| Chỉ sao lưu khi sạc | Tắt |

Khi Android tiếp tục truyền nền, hiển thị thông báo tiến độ và tuân thủ giới hạn của phiên bản Android đang hỗ trợ. Nếu hệ điều hành dừng tiến trình, tự tiếp tục khi ứng dụng hoạt động lại.

## 6. Gợi ý kỹ thuật và thứ tự triển khai

Đánh giá ASP.NET Core tích hợp trong LocalVault Windows, Android native bằng Kotlin, khám phá thiết bị qua mDNS/DNS-SD và SQLite hiện có. Đây là lựa chọn đề xuất. Kiểm tra tính phù hợp với mã nguồn, bản đóng gói portable và các phiên bản hệ điều hành trước khi quyết định.

1. Xây dựng luồng hoàn chỉnh cho một thiết bị và một album, từ ghép nối tới tự sao lưu và chống trùng khi mở lại hai ứng dụng.
2. Bổ sung truyền tiếp sau gián đoạn, đồng bộ cấu hình album hai phía, khôi phục sau cài lại và quản lý nhiều điện thoại.
3. Hoàn thiện Live Photo, chạy nền tùy chọn, phục hồi lỗi, kiểm thử tải lớn và tối ưu HDD.

Chưa mở rộng sang truy cập ngoài LAN, đồng bộ xóa hai chiều, tự xóa ảnh trên điện thoại, iOS hay trình duyệt toàn bộ thư viện trên điện thoại.

## 7. Tiêu chí nghiệm thu

- Thử cả hai thứ tự mở ứng dụng và trường hợp PC đổi IP. Thiết bị đã ghép nối tự sao lưu mà không cần thao tác thêm.
- Với 20.000 tệp, trong đó 19.900 tệp đã sao lưu và 5 trong 100 tệp còn lại đã có trong kho từ nguồn khác, chỉ truyền nội dung của 95 tệp mới. Mở lại khi không có thay đổi thì không truyền lại nội dung tệp.
- Ngắt Wi-Fi giữa lúc truyền video lớn, khởi động lại PC hoặc Android và kiểm tra tiếp tục đúng vị trí, mã băm cuối khớp, không tạo bản trùng.
- Cài lại Android, ghép nối lại và khôi phục từ PC. Các album đã chọn và lịch sử được giữ lại. Không tải lên lại toàn bộ thư viện.
- Hai điện thoại có cùng ảnh thì chỉ lưu một bản vật lý, ghi nhận cả hai nguồn và hiển thị một lần trong dòng thời gian chung.
- Kiểm tra bỏ chọn album, xóa chủ động, thiếu quyền, hết dung lượng, ngắt ổ lưu trữ, thu hồi thiết bị, tệp hỏng và ảnh động đến khác phiên.
- Kiểm tra với kho thử nghiệm riêng, không dùng kho ảnh thật để thử lỗi. Cung cấp hướng dẫn build, cài đặt, ghép nối, kết quả kiểm thử và nêu rõ phần nào chưa kiểm chứng trên điện thoại thật.
