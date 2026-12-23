# LocalVault v2.2.0 — Duyệt kho PC và tải từ điện thoại

Hãy triển khai v2.2.0 trên nền v2.1.0 đã nghiệm thu. Đọc PHONE_SYNC.md và LOCALVAULT_V2.1_PROMPT.md. Mục tiêu là người dùng có thể mở điện thoại, tìm ảnh trong kho PC, xem trước rồi tải bản gốc về album **LocalVault**. Giữ nguyên thao tác gửi từ PC của v2.1.

## Cấp quyền trên PC

Trong Đồng bộ điện thoại → Kết nối, thêm mục **Quyền xem thư viện** theo từng thiết bị. Mặc định tắt, kể cả thiết bị đã ghép nối trước khi nâng cấp. Cho phép chọn các album cụ thể hoặc toàn bộ thư viện thông thường. Bao gồm dữ liệu Google Takeout đã nhập nếu thuộc phạm vi được cấp. Giữ quyền này độc lập với quyền sao lưu lên PC và nhận tệp do PC chủ động gửi.

PC phải lọc kết quả theo quyền trước khi phân trang, kể cả số lượng, ảnh bìa, tìm kiếm, ảnh thu nhỏ và video. Kiểm tra lại khi xem, tải hoặc tiếp tục tác vụ. Không để lộ Locked, thùng rác, đường dẫn nội bộ hay dữ liệu thiết bị khác ngoài phạm vi được cấp. Khi thu hẹp quyền hoặc thu hồi, chặn truy cập tiếp theo, dừng tác vụ duyệt bị mất quyền và xóa bộ nhớ đệm liên quan khi Android nhận thay đổi. Giữ các bản gốc đã lưu trên điện thoại.

## Trải nghiệm Android

1. Thanh điều hướng dưới gồm **Sao lưu · Thư viện · Thư mục · Lịch sử**. Thư viện hiển thị tên PC, trạng thái kết nối và hướng dẫn phù hợp khi chưa ghép nối, PC ngoại tuyến hoặc chưa cấp quyền.
2. Hiển thị lưới theo ngày chụp, mới nhất trước. Hỗ trợ Tất cả, Album, Video, Yêu thích và tìm theo tên tệp hoặc album. Phân trang, tải ảnh thu nhỏ theo vùng đang xem, giới hạn dung lượng bộ nhớ đệm và giữ vị trí cuộn khi quay lại.
3. Chạm để xem ảnh toàn màn hình, phóng to, vuốt chuyển ảnh hoặc phát video qua LAN có tua. Xem trước không tự lưu bản gốc vào Thư viện Android.
4. Nhấn giữ để chọn nhiều mục hoặc tải từ màn xem chi tiết. Phân biệt “Chỉ có trên PC”, “Đã có trên điện thoại”, “Đang tải”, “Lỗi” và “Chưa kiểm tra”. Nếu quyền đọc ảnh hạn chế, tránh khẳng định tệp chưa có khi chưa đủ dữ liệu.
5. Nhấn **Tải về điện thoại** để xem số mục cần tải, số đã có, dung lượng và đích **Album LocalVault**. Xác nhận một lần cho cả lô. Sau khi xong, cho phép mở album và cập nhật dấu trạng thái ngay.

## Dùng chung cơ chế tải của v2.1

Tái sử dụng hàng đợi, đối chiếu SHA-256, lưu MediaStore, thông báo, lịch sử, tạm dừng và tiếp tục. Mọi ảnh và video tải mới đều vào Pictures/LocalVault/ giống khi PC gửi. Không tạo album thứ hai. Nếu hai bên cùng yêu cầu một tệp cho cùng thiết bị, dùng chung tác vụ. Khi PC ngoại tuyến, hiển thị trạng thái chờ kết nối cho tác vụ đã tạo.

## Nghiệm thu

- Kiểm thử kho lớn bằng dữ liệu thử, gồm ảnh Takeout, video và nhiều album. Kiểm tra phân trang, tốc độ cuộn, tìm kiếm, xem trước và tua video.
- Dùng hai thiết bị có quyền khác nhau. Kiểm tra việc đổi quyền khi đang duyệt hoặc tải và xác nhận không thể lấy nội dung bị cấm bằng mã mục cũ.
- Tải cùng ảnh từ cả PC và Android, xác nhận chỉ có một bản gốc trong album LocalVault. Kiểm tra ảnh đã xóa khỏi điện thoại có thể tải lại và sao lưu hiện tại không tạo bản trùng.
- Đặt phiên bản chung 2.2.0 trong Directory.Build.props, đồng bộ AssemblyVersion và FileVersion. Build PC và APK, kiểm tra nhãn phiên bản, cập nhật tài liệu và báo rõ kết quả đã kiểm thử.

Dừng ở v2.2.0. Không triển khai khôi phục toàn bộ thiết bị, chuyển máy, xóa từ xa hay đồng bộ thao tác xóa.
