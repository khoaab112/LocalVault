# LocalVault USB – Bàn giao ngày 25/12/2026

Đã thử kết nối thật trên Windows với Xiaomi 14 Pro. **Ghép đôi lần đầu thành công trong kho thử riêng, không dùng Wi-Fi.** Còn các trường hợp chưa nghiệm thu bên dưới.

## Kết quả trên Xiaomi 14 Pro

- Lúc đầu ADB nhận máy nhưng Windows chưa thấy WPD. Sau khi người dùng chọn Truyền tệp, Windows nhận bộ nhớ và đọc được tệp nhận diện. Đã cài đè APK debug bằng adb install -r, giữ dữ liệu cũ. Máy đã có quyền thư mục, quyền đọc nội dung và thông báo từ trước.
- Mở LocalVault với cáp đã cắm và kho thử mới. Trước khi người dùng đồng ý, tệp đọc qua MTP báo hello, chưa ghi nhớ PC, danh mục rỗng. Kho thử không có hồ sơ và không có quyền Wi-Fi.
- Windows gửi yêu cầu lúc 11:16:43. Người dùng xác nhận trên cả hai máy. Android báo accepted trong khi danh mục vẫn rỗng và chưa lưu tin cậy. Windows gửi xác nhận cuối lúc 11:17:33 và cấu hình lúc 11:17:35. Khoảng 50 giây giữa hai lần gửi gồm cả thời gian chờ thao tác và phản hồi MTP, chưa xác định nguyên nhân cụ thể.
- Ở pha ready, điện thoại đã ghi nhớ khóa PC, danh mục công khai vẫn rỗng và dữ liệu mã hóa đã xuất hiện. Kho thử có 1 liên kết, 19 album, 0 album được chọn và không có token Wi-Fi. Không chạy sao lưu ảnh.
- Cắm lại khi hai ứng dụng đang chạy đã tạo phiên khác. PC gửi resume lúc 11:18:25, confirm lúc 11:19:16 và config lúc 11:19:21. Android tự xác thực, trả về ready, không cần xác nhận lại. Độ trễ giữa resume và confirm là 51 giây.
- Bản APK cuối trì hoãn dọn tệp yêu cầu và tiến độ ít nhất 10 giây để Windows có thời gian hoàn tất thao tác MTP. Sau khi cập nhật APK và đóng mở lại LocalVault trên PC, hai bên tự kết nối bằng phiên thứ ba. PC gửi resume lúc 11:20:52, confirm lúc 11:20:56 và config lúc 11:20:59. Android báo ready. Lúc 11:21:12 không còn tệp yêu cầu hoặc tiến độ trong hộp thư. Kho thử vẫn có đúng 1 liên kết, 19 album, 0 album được chọn. Thời gian 7 giây là kết quả một lần đo, chưa phải mức đảm bảo. Lần rút cắm cáp trước đó chạy trên APK trước thay đổi dọn tệp.
- Kho thử dùng tham số `--usb-demo b3f816d23bf2489cae84807eef460bc5`. Kho chính có danh tính PC riêng, lần đầu dùng kho chính phải xác nhận lại.

## Cập nhật trạng thái và hộp thoại USB

- Windows đọc tệp nhận diện trực tiếp qua IStream trong bộ nhớ. Tệp ảnh và video cũng dùng luồng đọc trực tiếp. Yêu cầu và tiến độ được ghi qua IFileOperation với cờ không hiện giao diện và dừng khi lỗi. Đã bỏ đường sao chép Folder.CopyHere. Với trình điều khiển không có luồng đọc, app báo lỗi thay vì mở cửa sổ sao chép Explorer.
- Thẻ thiết bị hiển thị Wi-Fi và USB độc lập. Khi chờ xác nhận có thẻ riêng với nút hủy. Nút tạm dừng chỉ dành cho tác vụ đang chạy. Các trạng thái khác gồm chưa chọn thư mục, thư mục trống, chờ sao lưu, tiếp tục và đã sao lưu xong.
- Sau khi người dùng đã chọn một thư mục có một tệp trong kho thử, lần thử 11:32:48 gửi resume, 11:32:50 gửi confirm và 11:32:52 gửi running rồi complete. Gói cấu hình tiếp theo và trường backupState trên Android đều báo Complete. Không có tệp tạm trong usb-probe.
- Windows phát hiện giao diện Android qua GUID của giao diện ADB, không chạy lệnh adb trong sản phẩm. Khi rút cáp lúc 11:34:19, Android=False và MTP=0. Từ 11:34:35 tới 11:34:40 ghi nhận Android=True và MTP=0. Với máy không cung cấp giao diện dữ liệu nào, chỉ có thể hiển thị chờ kết nối.
- Bật Truyền tệp sau giai đoạn chỉ sạc đã tự tạo phiên mới lúc 11:35:09, xác nhận lúc 11:35:12 và hoàn tất lúc 11:35:15. Cả PC và Android ghi nhận Complete, kho thử vẫn có 1 bản ghi tệp.
- [Kiểm thử .NET sau cập nhật](artifacts/usb-validation/usb-ui.trx) có 107 ca đạt, gồm trường hợp thư mục chưa chọn, trống, đã sao lưu một phần, hoàn tất và tạm dừng.

## Kết quả phiên sao lưu và tạm dừng

- Trước khi sửa, một thư mục có 140 mục trong danh mục Android nhưng 141 nguồn trong kho thử. Trạng thái cần đối chiếu đã bị hiển thị chung với chờ sao lưu. Bản mới so sánh dấu kiểm SHA-256 của danh sách tên và kích thước tệp, chỉ trong danh mục mã hóa sau xác thực. Nếu MTP có thêm một mục, app dùng chênh lệch số byte để tìm ứng viên, sau đó kiểm chứng danh sách còn lại. Nếu không xác minh được, app vẫn báo cần đối chiếu. Không xóa tệp dư.
- Phiên mới với bốn thư mục trên Xiaomi đã xác minh đủ 140, 19, 1 và 1 mục theo Android. Kho thử giữ nguyên 258 bản ghi nguồn trong toàn bộ lịch sử. PC và điện thoại cùng ghi nhận Unchanged ở phiên bản cấu hình 27. Không suy ra tổng số tệp trong kho từ số mục của các thư mục đang chọn.
- Nút trên PC và Android dùng trạng thái hoàn thành khi đã xong. Phiên đối chiếu không phát sinh tệp mới hiện “Không có sự thay đổi”. Khi PC yêu cầu tạm dừng, PC lưu trạng thái ngay và chờ phiên bản xác nhận của Android qua USB hoặc Wi-Fi. Hiệu ứng chờ trên PC kết thúc khi nhận xác nhận, ngắt kết nối hoặc sau 15 giây. Hết thời gian chờ không tự tiếp tục sao lưu.
- Khi mất USB trong lúc chép, hủy thao tác đang chạy và giữ dữ liệu đã xác minh. Chỉ có thể tiếp tục qua Wi-Fi nếu đã ghép riêng và liên lạc được. Khi mất Wi-Fi, phần dữ liệu đang nhận có thể được dùng lại nếu nguồn và mã băm còn khớp. Nếu USB đã xác thực, app ưu tiên USB. Chưa thử rút cáp hay ngắt Wi-Fi giữa một tệp lớn trên điện thoại thật ở lần cập nhật này.
- Trên điện thoại, chạm thẻ thiết bị để mở tùy chọn quên USB. Trên PC, khi phát hiện Android mà chưa đọc được bộ nhớ, thẻ hiển thị hướng dẫn mở khóa và chọn Truyền tệp.
- Lúc 11:48, sau khi người dùng chọn thêm một thư mục, trạng thái chuyển thành Complete ở cấu hình 30. Đã xem giao diện thật trên Xiaomi, nhãn “Đã sao lưu xong” nằm giữa và thẻ USB báo đã kết nối. Lần quét kế tiếp với năm thư mục trả về Unchanged ở cấu hình 31 trên cả hai máy. Kho thử có 264 bản ghi nguồn.
- Người dùng cho biết đã thử tạm dừng và tiếp tục. Nhật ký phiên 11:48 không có bản ghi tạm dừng mới và không thấy mã xác nhận trong tệp nhận diện cuối phiên, nên chưa xác minh trọn vẹn hiệu ứng chờ hai chiều trên thiết bị thật.
- [Kết quả .NET](artifacts/usb-validation/usb-state.trx) gồm 108 kiểm thử đạt. Bản Release Windows và APK debug đã build thành công. APK đã xác minh chữ ký và cài lên Xiaomi.

## Lưu lựa chọn và sao lưu lại tệp đã xóa

- Android chuyển về đầu màn Sao lưu sau khi lưu lựa chọn thư mục qua Wi-Fi hoặc xếp được yêu cầu USB. Nếu chưa thể gửi yêu cầu USB, app giữ bản chỉnh sửa tại tab Thư mục. Đã bỏ Quét lại khỏi màn chính và hộp thoại thiết bị trên Android.
- Trước đây nút sao lưu lại chỉ tăng số lần quét cho Wi-Fi và gỡ chặn nhập lại. Bản mới yêu cầu chạy USB ngay khi đã kết nối và không tạm dừng. Chỉ các thư mục đã chọn được xét. Tệp trong Thùng rác vẫn cần khôi phục tại đó.
- [110 kiểm thử .NET đạt](artifacts/usb-validation/usb-reimport.trx). Hai ca mới chạy luồng nhận tệp USB và Wi-Fi ở lớp lưu trữ với ảnh thử, kiểm tra cả khi tệp còn trong Thùng rác, sau khi xóa vĩnh viễn, lúc đang tạm dừng và khi nhận lại. Đã đối chiếu nội dung tệp sau khi nhập lại.
- Đã cập nhật APK trên Xiaomi, mở lại kho demo và xác nhận cả sáu thư mục đã chọn hoàn tất. Không xóa tệp thật để kiểm thử. Chưa thao tác lưu lựa chọn trên điện thoại thật sau bản sửa này.

## Thiết lập lần đầu

1. Chạy [LocalVault.App.exe](src/LocalVault.App/bin/Release/net10.0-windows/LocalVault.App.exe) trong thư mục build, giữ các DLL và thư mục đi kèm. Bản này cần runtime .NET 10 cho Windows Desktop và ASP.NET Core. Không cần tham số demo.
2. Cài [LocalVault Sync debug](android/build/outputs/apk/debug/LocalVaultSync-debug.apk) trên Android 10 trở lên. Mở ứng dụng, chọn **Thiết lập USB · Cấp quyền thư mục**, cấp quyền đọc và ghi đúng thư mục **Download/LocalVault** của bộ nhớ trong. Tạo thư mục này nếu chưa có. Cho phép thông báo nếu muốn nhận yêu cầu khi chạy nền.
3. Cắm cáp dữ liệu, mở khóa điện thoại, chọn **Truyền tệp** trong thông báo USB của Android. Windows kiểm tra định kỳ từ khi mở ứng dụng. Trong **Đồng bộ điện thoại**, kiểm tra tên và mã thiết bị, chọn **Cho phép kết nối** trên đúng máy. **Bỏ qua** ẩn yêu cầu trong lần cắm đó.
4. Mở thông báo hoặc LocalVault Sync, kiểm tra tên PC và chọn **Cho phép** trong 90 giây. Khi Android hỏi, cấp quyền đọc ảnh, video và thông tin vị trí gốc để ứng dụng đọc được bản gốc. Nếu yêu cầu hết hạn, gửi lại từ PC.
5. Chọn thư mục cần sao lưu và lưu lựa chọn. Trạng thái tạm dừng vẫn có hiệu lực khi kết nối lại. Ghép Wi-Fi bằng QR riêng nếu cần dự phòng.
6. Để thu hồi, chọn **Quên thiết bị USB** ở thẻ điện thoại trên PC hoặc chạm thẻ thiết bị trên trang chính Android rồi chọn **Quên thiết bị USB** và xác nhận. Khi một bên đã quên, lần kết nối mới cần xác nhận lại. Dữ liệu đã sao lưu và quyền Wi-Fi được giữ lại.

## Mã nguồn và kiểm thử

- [Phát hiện và điều phối trên PC](src/LocalVault.App/PhoneHost.Discovery.cs), [xác thực phiên](src/LocalVault.Core/Sync/UsbHandshake.cs), [kênh Android](android/src/main/java/vault/sync/UsbChannel.java) và [tệp nhận diện](android/src/main/java/vault/sync/UsbDescriptor.java).
- Windows Release build thành công. Android Gradle assembleDebug thành công, apksigner xác minh chữ ký APK v2. Bản Android dùng khóa debug. Gradle báo API cũ trong MainActivity và cảnh báo tương thích Gradle 9.
- [Kết quả .NET](artifacts/usb-validation/usb-final.trx) có 105 kiểm thử đạt. Các ca liên quan gồm từ chối sai khóa, sai đích, sai phiên, hết hạn, phản hồi lặp, đóng phiên, mở danh mục đã mã hóa, giữ tạm dừng, lựa chọn và token Wi-Fi sau khi quên USB, dữ liệu thiếu và chống trùng nguồn.
- Lệnh kiểm tra từ thư mục dự án trên PowerShell

```powershell
dotnet build LocalVault.slnx -c Release --no-restore -m:1
dotnet test tests/LocalVault.Core.Tests -c Release --no-build --logger "trx;LogFileName=usb-final.trx" --results-directory artifacts/usb-validation
Set-Location android
.\gradlew.bat --offline assembleDebug
```

## Nghiệm thu theo kế hoạch

| Tình huống trên điện thoại thật | Kết quả | Lý do và phạm vi đã kiểm tra |
| --- | --- | --- |
| Cắm trước và sau khi mở PC | Đạt | PC tự thấy máy cắm sẵn và tự nhận sau khi rút cắm lại, không quét thủ công. |
| Khóa, chỉ sạc, đổi MTP, thiếu quyền thư mục và ảnh/video | Chưa thử | Đã thấy chuyển từ chỉ ADB sang MTP. Chưa thử khóa và thiếu quyền. |
| Lần đầu ở màn hình chính, chạy nền, tắt thông báo | Chưa thử | Đã nhận yêu cầu lần đầu qua MTP. Chưa tách riêng các trạng thái chạy nền và tắt thông báo. |
| Bỏ qua, từ chối, hết hạn, rút cáp, phản hồi cũ | Chưa thử | Kiểm thử .NET bao phủ phản hồi không hợp lệ và đóng phiên. Chưa thao tác giao diện hai bên. |
| Khởi động lại hai app và tự xác thực | Đạt | Android đã khởi động lại khi cập nhật APK, sau đó PC mở lại kho thử với cáp cắm sẵn. Phiên mới được xác nhận tự động. |
| Quên từ từng bên khi trực tuyến và ngoại tuyến | Chưa thử | Đã kiểm thử kho dữ liệu Windows với quyền Wi-Fi độc lập. |
| Hai máy cùng cắm | Chưa thử | Cần hai thiết bị. Đã kiểm thử từ chối phản hồi sai danh tính. |
| Rút cáp giữa tệp, có và không có Wi-Fi | Chưa thử | Đã kiểm thử nhập tệp thiếu, chống trùng và lưu trạng thái trong Core. Cần thử chuyển giao thức thực. |
| Không lộ album hoặc ảnh bìa trước xác thực | Chưa thử | Đạt kiểm tra danh mục rỗng qua MTP trước khi hoàn tất xác thực. Chưa theo dõi riêng lượt đọc ảnh bìa. |

## Kiểm tra tiếp theo trên thiết bị thật

Dùng điện thoại chưa ghép Wi-Fi và chưa cấp quyền ảnh/video. Cấp riêng quyền thư mục, bật MTP, kiểm tra phần payload của usb-link.json chỉ có danh mục rỗng. Sau khi cho phép trên PC, kiểm tra Android hiện đúng tên PC mà chưa cần quyền ảnh. Thử từ chối trước, sau đó gửi lại, chấp thuận và kiểm tra PC chờ quyền ảnh. Chỉ sau khi cấp quyền mới kiểm tra danh mục và sao lưu. Kênh nhận yêu cầu đầu tiên đã hoạt động trên máy có sẵn quyền. Cần lặp lại khi chưa có quyền đọc nội dung.

## Giới hạn

- Dùng Windows Shell/MTP và Android Storage Access Framework. Một số máy có thể cập nhật chậm danh sách tệp hoặc không phát tín hiệu USB cho ứng dụng. Android có thể giới hạn thời gian chạy dịch vụ nền. Khi đó cần mở lại app và có thể phải gửi lại yêu cầu.
- Tệp nhận diện giới hạn 1 MiB tính cả chữ ký và dữ liệu mã hóa. Kênh đọc tối đa 256 mục trong thư mục trao đổi. Hỗ trợ album bộ nhớ trong. Android hiện ghi nhớ một PC USB tại một thời điểm.
- Yêu cầu có thời hạn dựa trên đồng hồ hai máy. Nên bật giờ tự động. Mỗi phiên có mã mới và khóa giải mã riêng trên PC. Tệp danh mục có thể còn trong Download nếu Android dừng đột ngột nhưng nội dung album được mã hóa. Không chia sẻ token Wi-Fi qua tệp USB.
- Quyền trong LocalVault chỉ chi phối hoạt động của ứng dụng. Khi bật MTP, File Explorer vẫn có thể truy cập dữ liệu Android cho phép.
