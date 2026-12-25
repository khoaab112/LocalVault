# LocalVault – Tự nhận USB và ghi nhớ thiết bị

Tài liệu bàn giao triển khai cho LocalVault trên Windows (PC) và LocalVault Sync trên Android (MB). Phương án B đã chốt. Tài liệu này mô tả hành vi cần đạt, chưa triển khai trong mã nguồn.

## Mục tiêu và phạm vi

PC chủ động phát hiện điện thoại và gửi yêu cầu kết nối. Lần đầu, người dùng phải đồng ý trên cả hai máy. Những lần sau, chỉ cần cắm cáp nếu hai bên vẫn tin cậy nhau và Android đã cho phép truyền tệp.

Bỏ bước chọn chế độ USB trong app MB. Giữ nguyên chức năng ghép đôi Wi-Fi, lựa chọn album, quy tắc sao lưu và trạng thái tạm dừng hiện có. Trạng thái “Sẵn sàng” không tự động bật lại tác vụ người dùng đã tạm dừng.

## Kịch bản 1 – Lần đầu cắm cáp

1. PC tự kiểm tra khi mở app với cáp đã cắm và khi có thiết bị mới. Không yêu cầu nhấn quét. Nếu có nhiều điện thoại, hiển thị riêng từng máy và gửi yêu cầu đúng máy được chọn.
2. Nếu Windows thấy điện thoại nhưng chưa đọc được bộ nhớ, PC hiển thị “Đã phát hiện điện thoại. Hãy mở khóa và chọn Truyền tệp trong thông báo USB.” Tự kiểm tra lại khi trạng thái thay đổi. Khi đã truy cập được, chuyển sang bước tiếp theo ngay cả khi người dùng không rút cáp.
3. Nếu bộ nhớ đọc được nhưng chưa có thông tin nhận diện LocalVault, PC hướng dẫn “Hãy mở LocalVault Sync trên điện thoại để hoàn tất thiết lập.” MB tự chuẩn bị kênh nhận yêu cầu. Nếu Android yêu cầu quyền thư mục, giải thích và hướng dẫn cấp quyền trong bước thiết lập ban đầu.
4. Khi nhận diện được MB, PC hiển thị tên điện thoại và hai nút **Cho phép kết nối** / **Bỏ qua**. Chỉ gửi yêu cầu khi người dùng chọn cho phép. Bỏ qua thì không hiện lại liên tục trong cùng lần cắm.
5. PC hiển thị “Đang chờ điện thoại xác nhận”. MB hiển thị “Máy tính [tên PC] muốn kết nối qua USB để sao lưu các album bạn chọn” cùng hai nút **Cho phép** / **Từ chối**. Nếu MB đang chạy nền, dùng thông báo khi được phép. Nếu không thể thông báo, PC hướng dẫn mở app MB. Khi mở app, MB tự hiện yêu cầu còn hiệu lực.
6. Khi MB đồng ý và hai bên xác thực thành công, mỗi bên lưu danh tính của bên kia. PC và MB hiển thị “USB đã kết nối”. Áp dụng cấu hình đồng bộ hiện có. Nếu còn thiếu quyền đọc ảnh hoặc video trên Android, MB hướng dẫn cấp đúng quyền và PC báo đang chờ quyền đọc nội dung.
7. Nếu MB từ chối, PC báo “Điện thoại đã từ chối kết nối”. Nếu hết hạn hoặc bị hủy, PC báo đúng lý do và cho phép gửi lại thủ công. Không lưu liên kết hoàn tất, không tự gửi yêu cầu lặp lại.

## Kịch bản 2 – Cắm lại máy đã ghi nhớ

- PC tự phát hiện, kiểm tra quyền truy cập bộ nhớ và xác thực lại danh tính hai bên cho phiên mới. Không cần bấm xác nhận nếu cả hai bên vẫn ghi nhớ nhau.
- Nếu Android chưa cho truyền tệp, PC chờ như bước 2. Khi quyền được cấp lại, tiếp tục xác thực mà không bắt ghép đôi lại chỉ vì thiếu quyền tạm thời.
- Nếu một bên đã quên thiết bị, cài lại app làm mất danh tính hoặc danh tính thay đổi, quay về quy trình cấp quyền lần đầu. Không tin cậy chỉ dựa vào tên máy, cổng USB hoặc tệp còn sót lại.

## Kịch bản 3 – Rút cáp và chuyển sang Wi-Fi

- Rút cáp khi đang chờ xác nhận thì hủy yêu cầu. Phản hồi đến muộn không được mở phiên mới.
- Rút cáp khi đang đồng bộ thì dừng phiên USB an toàn và giữ liên kết. Không đánh dấu tệp đang chép dở là hoàn tất.
- Ưu tiên USB sau khi xác thực thành công. Trong lúc chờ, không làm gián đoạn Wi-Fi đã được phép. Khi mất USB, chỉ chuyển về Wi-Fi nếu đã ghép đôi riêng và hiện kết nối được. Nếu không, hiển thị “Chờ kết nối”.
- Không để hai giao thức sao lưu trùng một tệp. Chuyển giao thức phải giữ lựa chọn album, tiến độ đã xác nhận và trạng thái tạm dừng.

## Kịch bản 4 – Thu hồi quyền

Cả PC và MB đều có **Quên thiết bị USB**. Khi người dùng xác nhận, xóa quyền tin cậy USB cục bộ, đóng phiên liên quan và hủy yêu cầu đang chờ. Thao tác này phải có hiệu lực kể cả khi máy kia ngoại tuyến. Lần cắm tiếp theo yêu cầu cả hai bên đồng ý lại. Giữ nguyên dữ liệu đã sao lưu và quyền Wi-Fi độc lập.

## Ranh giới quyền truy cập

- Phân biệt ba việc riêng biệt gồm Windows nhận ra thiết bị, Android cho phép truy cập bộ nhớ qua MTP và hai ứng dụng đồng ý liên kết. Quyền đọc ảnh/video của app MB cũng cần được kiểm tra riêng.
- Khi Windows không thấy giao diện dữ liệu, chẳng hạn với cáp chỉ sạc, PC không thể khẳng định có điện thoại đang cắm. Hiển thị “Chờ kết nối USB” kèm gợi ý kiểm tra cáp dữ liệu. Khi chưa rõ nguyên nhân, dùng “Chưa thể truy cập tệp”, tránh khẳng định người dùng đã từ chối.
- Trước khi hai bên xác thực, LocalVault chỉ kiểm tra khả năng truy cập và trao đổi dữ liệu tối thiểu để nhận diện, xin phép và xác thực. Chưa công bố hay quét danh sách album cho phiên USB, đọc ảnh, tải ảnh bìa, nhận lệnh đồng bộ hoặc sao lưu qua USB. Quyền trong LocalVault không kiểm soát File Explorer.
- Mỗi yêu cầu phải gắn với đúng cặp thiết bị và phiên hiện tại, có hạn sử dụng và chỉ được chấp nhận một lần. Tệp cũ, phản hồi sai máy hoặc phản hồi sau khi rút cáp không được mở phiên.

## Điểm bắt đầu cho người triển khai

Đây là gợi ý kỹ thuật. Có thể thay đổi cách triển khai nếu vẫn đáp ứng các kịch bản trên.

| Thành phần | Nội dung cần rà soát |
|---|---|
| `src/LocalVault.Wpd/PortableShellDemo.cs` | Tách phát hiện thiết bị Windows khỏi kiểm tra MTP và tìm tệp nhận diện. |
| `src/LocalVault.App/MainWindow.Phone.cs`, `PhoneHost.Usb.cs`, `PhoneHost.cs` | Luồng tự nhận, trạng thái chờ, xác thực trước khi đọc ảnh bìa hoặc chạy tác vụ, chuyển giao thức. Kiểm tra các nhánh đang phụ thuộc `App.UsbDemo`. |
| `src/LocalVault.Core/Sync/PhoneStore.cs`, `UsbLinkDescriptor.cs` | Lưu và thu hồi liên kết, tách danh tính tối thiểu khỏi danh mục album. |
| `android/src/main/java/vault/sync/` | Rà soát `MainActivity.java`, `SyncService.java`, `UsbDescriptor.java` và `UsbProgress.java`. Bỏ phụ thuộc vào thao tác chọn USB, xử lý yêu cầu và quyền truy cập thư mục. |

Kênh trao đổi hiện có dùng thư mục `Download/LocalVault/`. Nếu tiếp tục dùng kênh này, cần chứng minh bằng thử nghiệm rằng MB nhận được yêu cầu đầu tiên khi chưa ghép đôi và chưa công bố album. Khi MTP chưa hoạt động, PC phải chờ trước khi gửi yêu cầu qua thư mục này.

## Nghiệm thu và bàn giao

Kiểm thử trên Windows và điện thoại Android thật. Với mỗi mục, ghi đạt, lỗi hoặc chưa thử cùng lý do.

- [ ] Cắm trước và sau khi mở PC, không cần nhấn quét hoặc chọn USB trong MB.
- [ ] Điện thoại khóa, chỉ sạc, bật truyền tệp sau khi cắm, thiếu quyền thư mục và thiếu quyền ảnh/video được xử lý đúng tình trạng quan sát được.
- [ ] Lần đầu khi MB ở màn hình chính và khi chạy nền. Kiểm tra cả trường hợp tắt thông báo.
- [ ] PC bỏ qua, MB từ chối, yêu cầu hết hạn, rút cáp giữa chừng và phản hồi cũ đều không mở quyền đồng bộ.
- [ ] Cắm lại sau khi khởi động lại hai app, tự xác thực thành công mà không hỏi lại.
- [ ] Quên thiết bị từ từng bên khi trực tuyến và ngoại tuyến. Lần sau phải xin phép lại cả hai bên.
- [ ] Hai điện thoại cùng cắm không nhận nhầm yêu cầu hay quyền truy cập.
- [ ] Đang chép thì rút cáp, thử cả khi có và không có Wi-Fi đã cấp quyền. Kiểm tra không trùng tệp, không mất tiến độ đã xác nhận và không tự bỏ tạm dừng.
- [ ] Kiểm tra không lộ danh mục album hoặc ảnh bìa qua USB trước khi hoàn tất xác thực.

Bàn giao mã nguồn, kết quả build PC và Android, kết quả kiểm thử, hướng dẫn thiết lập lần đầu và các giới hạn còn lại. Ghi rõ trường hợp chưa kiểm tra trên thiết bị thật.
