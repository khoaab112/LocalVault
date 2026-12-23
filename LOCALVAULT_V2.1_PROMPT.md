# LocalVault v2.1.0 — Tải từ PC về điện thoại

Hãy triển khai bản v2.1.0 cho Windows và Android từ mã nguồn LocalVault v2.0.0. Đọc PHONE_SYNC.md và kiểm tra luồng ghép nối, hàng đợi, đối chiếu tệp và quyền thiết bị hiện có. Giữ tương thích dữ liệu cũ. Chỉ triển khai chiều gửi do người dùng khởi tạo trên PC trong phiên bản này.

## Thao tác trên PC

1. Khi người dùng chọn ảnh hoặc video trong thư viện, hiện nút xanh có biểu tượng điện thoại và chữ **Tải về điện thoại** ngay trước BtnBulkAddAlbum trong MainWindow.xaml. Chỉ hiện khi có thiết bị đã ghép nối, đang trực tuyến và hỗ trợ nhận tệp. Cập nhật ngay cả khi vùng chọn không đổi. Giữ nguyên nút Tải xuống hiện tại. Khi cửa sổ hẹp, giữ các lệnh truy cập được.
2. Mở hộp thoại chọn thiết bị. Tự chọn nếu chỉ có một máy. Nếu có nhiều máy, hiện tên, mã nhận diện, trạng thái và dung lượng trống của từng máy. Không tự chuyển sang máy khác khi mất kết nối.
3. Hiện ảnh xem trước, tổng số mục, số đã có, số cần tải và dung lượng cần thêm. Trong lúc đối chiếu hiện “Đang kiểm tra…”. Ghi rõ **Lưu vào album LocalVault**. Nếu thiếu chỗ hoặc không còn mục cần tải, giải thích và vô hiệu hóa nút gửi.
4. Khi xác nhận, tạo tác vụ bền vững theo đúng kho và thiết bị. Chỉ điện thoại đã cấp quyền nhận từ PC này mới tự nhận. Cho phép bật hoặc tắt quyền trên Android. Với thiết bị cũ chưa cấp quyền, hướng dẫn cấp quyền trước lần nhận đầu tiên.

## Quy tắc album dùng chung cho v2.1 và v2.2

- Tự tạo album **LocalVault** khi lưu tệp đầu tiên và dùng lại cho các lần sau. Ảnh và video cùng vào Pictures/LocalVault/ trên bộ nhớ dùng chung. Không hỏi nơi lưu, không chia theo ngày, máy gửi hoặc album nguồn.
- Dùng Android MediaStore với RELATIVE_PATH và IS_PENDING. Chỉ công bố tệp sau khi kiểm tra đủ byte và SHA-256. Dọn phần tải dở khi hủy. Xác minh ảnh và video hiện trong cùng album của ứng dụng Thư viện trên Xiaomi. Nếu trình xem ảnh nhóm khác, báo rõ kết quả thực tế.
- Giữ nguyên nội dung gốc, EXIF, ngày chụp và video. Tránh ghi đè bằng cách thêm hậu tố khi trùng tên khác nội dung. Bảo toàn các thành phần ảnh động mà kho hỗ trợ, nêu rõ giới hạn tương thích.
- Nếu đã có bản giống hệt trong phạm vi Android đọc được, báo “Đã có trên điện thoại”, giữ nguyên vị trí và bỏ qua. Không tự di chuyển hoặc nhân bản tệp cũ để đưa vào album. Nếu bản cũ đã bị xóa, cho tải lại.
- Sau khi lưu thành công, ghi nhận liên kết giữa tệp trong kho, thiết bị và URI trên Android để tránh sao lưu vòng lặp. Không tự bật sao lưu album LocalVault. Không thay đổi các lựa chọn đã lưu. Nếu người dùng chủ động chọn album này, vẫn đối chiếu nội dung trước khi gửi lên PC.

## Truyền và theo dõi

- Dùng kết nối LAN đã xác thực. Android lấy tác vụ và tải dữ liệu theo luồng từ PC. Kiểm tra quyền trên từng yêu cầu, chặn tệp Locked, thùng rác và truy cập ngoài kho. Khi thu hồi, dừng truyền và vô hiệu hóa tác vụ cũ.
- Dùng hàng đợi PC hiện có, ghi rõ chiều truyền và thiết bị. Trên Android hiện thẻ tải xuống riêng khi có tác vụ, có tiến độ sọc chuyển động, tốc độ, số mục, dung lượng, tạm dừng, tiếp tục và hủy. Đồng bộ trạng thái giữa hai bên. Dùng thông báo Android khi chạy nền.
- Đóng cửa sổ quản lý vẫn tiếp tục truyền. Khi mất mạng hoặc khởi động lại, khôi phục hàng đợi, kiểm tra lại nguồn và tiếp tục an toàn. Không tải lại mục đã hoàn tất khi mất phản hồi xác nhận. Lỗi từng tệp phải có lý do và cho phép thử lại. Ghi lịch sử hai bên. Không đồng bộ thao tác xóa.

## Nghiệm thu

Kiểm thử với kho riêng, một và nhiều thiết bị, thiết bị ngoại tuyến, thu hồi giữa chừng, thiếu dung lượng, trùng nội dung khác tên, trùng tên khác nội dung, video lớn, khóa màn hình, mất Wi-Fi và khởi động lại. Gửi cùng lô hai lần, xác nhận không có bản trùng và không phát sinh lượt sao lưu ngược. Kiểm tra sao lưu Android lên PC hiện có vẫn hoạt động.

Đặt phiên bản chung 2.1.0 trong Directory.Build.props, đồng bộ AssemblyVersion và FileVersion. Android lấy phiên bản từ cấu hình chung. Build PC và APK, cập nhật tài liệu và báo kết quả kiểm thử thực tế cùng phần chưa kiểm chứng. Chưa triển khai trình duyệt thư viện hay khôi phục thiết bị.
