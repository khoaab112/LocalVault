# LocalVault 2.0.5 · Kế hoạch cho Windows và Android

**24/12/2026 · Mốc mã nguồn 0abce84 · Chờ duyệt trước khi viết code**

**Quyết định đề xuất:** cho phép thử nghiệm USB độc lập sau khi duyệt. Chưa đủ bằng chứng để phát hành USB. Thử đầu tiên trên Xiaomi 14 Pro và Windows sạch xem PC có gửi được lệnh AOA ban đầu khi điện thoại đang dùng driver mặc định hay không. Nếu không qua được bước này, dừng tích hợp dù phần truyền tệp hoạt động trên máy lập trình.

Mục tiêu là cắm cáp dữ liệu sau lần cấp quyền đầu, tự sao lưu album đã chọn khi hệ điều hành cho phép. Một hồ sơ, một hàng đợi và cùng dữ liệu qua cả hai đường. Không dùng ADB, tethering, MTP để sao lưu, USB Debugging, root, cloud hay dịch vụ Windows mới. Không xóa nguồn, tự đổi driver hoặc đòi người dùng tạo lại kho.

## 1. Đường cơ sở và phạm vi kiểm tra

Đối chiếu README, ARCHITECTURE, HANDOFF, PROGRESS và PHONE_SYNC với các điểm vào đồng bộ, lưu trữ, UI, test và đóng gói. HANDOFF còn ghi 0.5.0. Lấy phiên bản từ mã build. Đây là rà soát theo luồng đồng bộ, chưa kiểm toán từng dòng của các tính năng độc lập như AI, bản đồ và OCR.

| Vị trí trong repo | Đã có | Khoảng trống hoặc việc cần sửa |
|---|---|---|
| Directory.Build.props, android/build.gradle:2–16, scripts/build-release-zip.ps1 | 2.0.0, Android vault.sync lấy cùng version, min 29, target 35, compile 36, Java 17. Script kiểm APK debug | Chỉ khi nghiệm thu mới đổi Version thành 2.0.5, AssemblyVersion và FileVersion thành 2.0.5.0, kiểm versionCode 20005. Xác nhận chứng thư trước cập nhật |
| android/src/main/java/vault/sync/DeviceIdentity.java, MainActivity.java | SHA-256 có tiền tố miền từ ANDROID_ID hoặc UUID dự phòng, cache, tên riêng Android, model, mã 4-4 | Mã rút gọn có thể trùng. Cache có thể khác ID hiện tại. Thiếu bí danh riêng phía PC và phân biệt sau reset |
| Lan.java:28–97, SyncService.java:47–51, PhoneHost.cs:86–117,176–224 | QR, HTTPS ghim SHA-256 chứng thư, UDP tìm PC theo pin, TCP/UDP 48672, PFX bảo vệ DPAPI CurrentUser, bearer riêng từng máy, PC lưu digest | Android ghi token vào SharedPreferences riêng, chưa thấy mã hóa bằng Keystore tại đây. Không gửi bearer trước khi kiểm pin |
| AndroidManifest.xml, SyncService.java:94–118,288–310,370–387,431–458, UploadBlock.java | Foreground service dataSync, onTimeout, MediaStore yêu cầu bản gốc, album theo volume/đường dẫn, hash rồi mở lại để truyền, buffer 4 MiB | Chưa có accessory filter/permission. Danh sách folders, selected và pending tăng theo số tệp. Tệp có thể đổi giữa hai lần mở |
| src/LocalVault.App/PhoneHost.cs:209–293 | Kiểm kho, xác thực lại trong semaphore chung, hủy theo ID, /pair, /config, /previews, /compare, /begin, /chunk | Dispatch gắn HTTP, transfers theo máy, khóa chung có thể chặn máy khác khi hash/ghi chậm. Tách lỗi đĩa khỏi lỗi đường truyền |
| src/LocalVault.Core/Sync/PhoneStore.cs:37–83,128–198 | phones.id GUID, token ngẫu nhiên 32 byte, chỉ mục unique DeviceKey trong JSON, revision, queue, events, revocations | Pair từ chối đổi key đã có. MainWindow.Phone.cs:532–555 chủ yếu tìm máy trùng key và hồ sơ chưa có key. Chưa đủ cho factory reset |
| PhoneStore.cs:260–300,333–435 | Compare theo nguồn, kích thước, tên, mtime và dấu thời gian đích. Begin kiểm hash bản có sẵn, cả Motion Photo. Append kiểm offset, flush, Commit kiểm SHA-256. Kích thước long, giới hạn 1 TiB | Resume lấy độ dài .part, chưa chứng minh từng đoạn đúng. Compare truy vấn và kiểm file theo từng mục. Metadata trùng chưa chứng minh nội dung y hệt |
| MainWindow.Phone.cs, Controls/PhoneHistory.xaml(.cs) | Tray, tùy chọn Run, danh sách, album, tiến trình, lịch sử | Bổ sung trạng thái hai đường, chính sách, mã chống trùng và phục hồi có xác nhận |

**Thư mục lưu trữ.** Hiện tệp gốc được xếp theo quý và tên sinh từ thời điểm/hash. Nhiều nguồn có thể trỏ cùng bản gốc. Đề xuất mỗi thiết bị có một thư mục logic theo phones.id qua phone_sources và vùng tạm riêng theo ID/hash. Giữ nguyên đường dẫn vật lý, không di chuyển hay nhân đôi media. Nếu bắt buộc một thư mục vật lý riêng chứa mọi bản gốc cho từng máy, cần duyệt thay đổi mô hình dùng chung trước khi làm.

## 2. Khả thi USB và lựa chọn triển khai

| Phương án | Giá trị | Điều kiện / quyết định |
|---|---|---|
| AOA + WinUSB qua .NET P/Invoke | PC làm USB host, Android chạy accessory, bulk IN/OUT, không cần mạng. Dùng API Windows có sẵn | Ưu tiên thử trên Win10/11 x64. Phải mở được interface ở cả hai trạng thái |
| AOA + libusb x64 | Thuận tiện dựng thử nghiệm và đối chứng lỗi backend | Vẫn cần driver phù hợp. Thêm DLL, kiểm giấy phép và kiến trúc khi đóng gói. Không giải quyết mặc nhiên việc driver MTP giữ interface |
| Gói INF riêng cho interface AOA | Có thể giúp sau khi máy chuyển mode | Cần catalog ký, kiểm quyền quản trị và gỡ sạch. VID/PID AOA dùng chung, có thể ảnh hưởng ứng dụng khác. Chưa đưa vào installer |
| MTP, ADB, tethering | Khác cơ chế kết nối yêu cầu | Loại khỏi phạm vi, kể cả làm đường dự phòng |

**Hai lần mở thiết bị phải thử riêng** [1–5].

1. Đăng ký CM_Register_Notification rồi liệt kê thiết bị đã cắm để tránh bỏ sự kiện. Callback chỉ xếp việc. Giới hạn vào ứng viên Android được người dùng cho phép thử, không phát lệnh vendor tới mọi USB. Trước AOA chưa có danh tính tin cậy. Lần đầu chủ động chọn “Kết nối USB”, giải thích MTP sẽ ngắt. Chỉ tự chuyển sau khi bật tùy chọn và nhận diện ứng viên đủ chắc để tránh gián đoạn thiết bị khác. Nếu không phân biệt được, yêu cầu chọn lại.
2. Nếu chưa ở AOA, thử control GET_PROTOCOL 51 trên endpoint 0 bằng tài khoản thường. Ghi mã lỗi, driver, OS, kết quả mở handle. Access denied khác với thiết bị trả phiên bản không hỗ trợ. Khi hợp lệ gửi thông tin phụ kiện 52 và START 53, đóng handle cũ. Không đặt khóa, token hoặc URL ngoài trong chuỗi phụ kiện.
3. Chờ thiết bị xuất hiện lại, đối chiếu topology cổng trong thời gian ngắn, không dùng làm ID. Kiểm VID 18D1, PID 2D00 hoặc 2D01, chỉ chọn interface accessory và hai bulk endpoint theo descriptor. Bỏ qua interface ADB. Không tự lặp START khi lỗi. Nếu đã ở AOA vào thẳng bước này. Mỗi máy có handle, timeout và hàng đợi riêng.
4. Windows chỉ tự gắn WinUSB theo điều kiện tương thích, ví dụ descriptor WINUSB [3]. Ghi driver trước và sau đổi mode. INF sau chuyển mode không sửa được lỗi ở bước 2. Không cài filter toàn hệ thống, không thay driver MTP/ADB. Nếu phải làm vậy, **No-Go**.
5. AOA và MTP không hoạt động đồng thời [1]. Cho phép bỏ qua USB cho lần cắm kế tiếp để người dùng rút/cắm lại dùng MTP. Kiểm phục hồi truyền tệp thông thường, cả khi PC treo hoặc thoát. Không cam kết sạc nhanh, tốc độ USB 3.x hay pin tăng khi tải cao. Đo bằng cáp dữ liệu và cổng thực, so với cáp chỉ sạc.

Android 10+ nằm trong phạm vi SDK nhưng phải kiểm feature android.hardware.usb.accessory, firmware và ROM từng máy. Khai báo required=false để máy không hỗ trợ vẫn dùng LAN. Chưa xác minh Xiaomi, Samsung, Oppo hay máy nào khác cho AOA.

## 3. Kiến trúc và luồng dữ liệu đề xuất

~~~mermaid
flowchart TD
    A[MediaStore và SyncService] --> B[Điều phối Android]
    B --> C[Lan HTTPS]
    B --> D[USB accessory và TLS]
    C --> E[PhoneHost HTTP]
    D --> F[WinUSB và TLS]
    E --> G[Xác thực và điều phối PC]
    F --> G
    G --> H[PhoneStore]
    H --> I[Staging và SHA-256]
    I --> J[Kho chung và SQLite]
    G --> K[UI và lịch sử]
~~~

Giữ Android chủ động gửi yêu cầu dù PC là USB host. Tách giao diện tác vụ SyncTransport khỏi Lan và hàm xử lý lệnh khỏi HttpContext. Giữ nguyên định dạng HTTPS cũ. USB dùng luồng hai chiều có TLS qua SslStream và SSLEngine, không mở cổng TCP mới. PoC phải kiểm tương tác đọc/ghi, đóng, timeout và phân mảnh thực tế.

- Bản tin có phiên bản, loại lệnh, request ID, độ dài, payload. Đàm phán khả năng sau xác thực. Chỉ chấp nhận lệnh đã định nghĩa. Giới hạn đề xuất cho bắt tay ứng dụng 16 KiB, JSON tối đa 2 MiB, chunk tối đa 4 MiB như PC. Kiểm trước cấp phát, giới hạn độ sâu và số phần tử. Offset và size 64 bit. Đọc USB với buffer đủ 16 KiB [2], ghép và tách khung qua nhiều lượt I/O, không coi một lần đọc là một chunk.
- Luồng chuẩn: xác thực → config/revision → danh sách album và preview khi cần → compare theo lô → hash nguồn cần kiểm → begin → saved/deleted hoặc send(offset) → chunk/ACK → kiểm toàn tệp → cập nhật lịch sử. Dùng cùng DTO và validator cho hai đường. Không gửi album hoặc ảnh bìa cho PC chưa tin cậy.
- Kiểm đường dẫn bằng VaultPaths, từ chối traversal, tên tuyệt đối, reparse point thoát kho, hash và phần mở rộng sai. PC tự sinh tên. Giới hạn số phiên chưa xác thực, thời gian chờ, dung lượng tạm và tốc độ thử ghép. Nhật ký chỉ gồm mã lỗi, mã phiên cục bộ và số liệu, lọc cả exception, không ghi token, pin, QR, đường dẫn riêng hay GPS.

## 4. Hồ sơ, xác thực và khôi phục

**Ba lớp riêng.** Giữ phones.id làm Vault Device ID. DeviceKey đầy đủ là gợi ý tra cứu, có phạm vi theo khóa ký, user và thiết bị [6]. Không lấy IMEI, MAC, serial, tên, IP hay cổng làm khóa. Mã hiển thị mặc định A82F-913B. Nếu trùng, tăng thêm nhóm 4 ký tự đến khi phân biệt được, gửi cùng mã về Android mới. Nếu trùng toàn bộ key, thêm hậu tố từ ID hồ sơ trên PC, khóa tự ghép và yêu cầu chọn thủ công. Bí danh PC lưu riêng để không bị Identify ghi đè.

**Bằng chứng tin cậy.** Giữ chứng thư PC và bearer ngẫu nhiên của từng máy. Android kiểm đúng chứng thư trước khi gửi bất kỳ bí mật nào qua TLS, PC xác thực token bằng digest và kiểm trạng thái thu hồi trước ghi. Đây là xác thực hai phía ở hai tầng, không phải mTLS. Token sao chép được vẫn có thể bị dùng lại. Chuyển lưu token sang bản mã bảo vệ bằng Android Keystore [7], kiểm đọc thành công rồi mới bỏ bản rõ. Giữ allowBackup=false, loại trừ bí mật khỏi chuyển máy, mất khóa thì vào phục hồi. Khi thay chứng thư hoặc lỗi DPAPI, chặn tự tin cậy và yêu cầu xác nhận mới.

| Trạng thái | Hành động |
|---|---|
| Đã ghép Wi-Fi, cắm USB | Mở accessory khi được Android cho phép, kiểm pin cũ, gửi token trong TLS, PC trả cùng ID. Không QR, không duyệt PC lần nữa |
| Chưa ghép, chỉ có USB | Mở cửa sổ ghép có thời hạn trên PC. Dùng TLS ghép tạm cách ly, người dùng so sánh fingerprint chứng thư đầy đủ trên hai màn hình và xác nhận trên điện thoại. Điện thoại gửi yêu cầu một lần trong kênh đã ghim, đối chiếu mã phiên ngẫu nhiên trên hai đầu, PC duyệt đúng phiên. Cấp token qua kênh này, xác nhận lưu, cấp quyền media và chọn album trước truyền. Hủy hoặc hết hạn thì vô hiệu hóa phiên. Không dùng mã thiết bị tĩnh làm mã ghép |
| Đã ghép USB, vào Wi-Fi | Dùng pin đã lưu cho discovery LAN hiện có, kiểm TLS và cùng token. Nếu broadcast bị chặn, cho nhập IP nội bộ, vẫn kiểm pin |
| Khởi động lại, đổi tên, đổi cổng, cập nhật cùng chữ ký | Giữ ID và quyền nếu pin/token hợp lệ. Khôi phục hàng đợi, tôn trọng pause. Thay tên không tạo hồ sơ |
| Xóa dữ liệu, gỡ/cài lại, mất UUID dự phòng | Có thể còn cùng Android ID nhưng mất bí mật. Chỉ gợi ý hồ sơ, yêu cầu người dùng duyệt |
| Factory reset, đổi user, ID, khóa ký hoặc máy mới | Không suy ra cùng máy. Mặc định đề nghị tạo mới. Chuyển hồ sơ cũ phải chọn rõ và cảnh báo máy trước sẽ bị ngắt |
| Khôi phục dữ liệu app | Không tin cache key hay bản sao token thiếu khóa Keystore. Kiểm lại quyền và hồ sơ, không tự hợp nhất nếu mâu thuẫn |

**Ba lựa chọn khi mất quyền:** tạo mới, khôi phục hồ sơ đã chọn, từ chối. Khi key đã có và chọn mới, giữ nguyên hồ sơ cũ, cấp định danh ngẫu nhiên riêng cho bản cài mới và lưu bền trước khi ghép. Không bỏ unique index, không ghi đè key đang thuộc máy khác. Trường hợp key khác cần thao tác rebind riêng, không nới lỏng Pair thông thường.

Khôi phục có xác nhận: tạm khóa job, hủy phiên cũ, kiểm tra xung đột, transaction đổi digest/key, tăng revision và thế hệ quyền, giữ ID, album, lịch sử, pause và dữ liệu. Sau commit không khôi phục token cũ kể cả khi mất phản hồi. Nếu Android chưa lưu được thì ghép phục hồi lại. Đối chiếu volume và đường dẫn, hỏi lại album không khớp. Quét xác minh hash trước khi dùng lại ID MediaStore có thể đã tái cấp. Chỉ gửi nội dung thiếu. Thu hồi chặn cả hai đường, xóa quyền phiên và vô hiệu mọi ACK cũ.

## 5. Điều phối, tự chạy và toàn vẹn

~~~mermaid
stateDiagram-v2
    [*] --> Waiting
    Waiting --> Authenticating: Có đường được phép
    Authenticating --> Ready: Tin cậy hợp lệ
    Authenticating --> Waiting: Thiếu quyền hoặc bị từ chối
    Ready --> Sending: Job được phép chạy
    Sending --> Switching: Đổi đường
    Switching --> Sending: Begin xác nhận offset
    Switching --> Waiting: Mất cả hai
    Sending --> Paused: Người dùng tạm dừng
    Paused --> Waiting: Người dùng tiếp tục
    Sending --> Ready: Đã xác minh
    Sending --> Revoked: Thu hồi
    Revoked --> Waiting: Ghép lại có duyệt
~~~

Sơ đồ mô tả một job. Lưu riêng trạng thái từng đường (vắng, cần quyền, xác thực, sẵn sàng, lỗi), đường đang dùng và trạng thái job. Mọi trạng thái đều chịu ưu tiên thu hồi, dừng và pause trước tự chạy. Dừng kết thúc job, giữ dữ liệu đã nhập, đợi lệnh mới.

- Tự động ưu tiên USB đã xác thực, còn một đường thì dùng đường được phép. Chỉ Wi-Fi hoặc chỉ USB cấm chuyển ngoài lựa chọn. Rút USB chỉ về LAN nếu cho phép và đã xác thực. Mất cả hai giữ checkpoint. Khi cắm lại kiểm tùy chọn tự tiếp tục và pause trước begin.
- PC cấp duy nhất một quyền ghi theo hồ sơ kèm generation, job ID và nguồn/hash. Máy khách dừng xếp chunk, chờ ACK hoặc hủy và đợi ghi cũ kết thúc, đổi generation, begin lại. Từ chối gói cũ kể cả sau khi reconnect. Không giữ khóa chung khi chờ USB. Bản LAN cũ không hỗ trợ đổi đường thì chờ hết tệp. Dùng khoảng ổn định trước khi nâng lên USB và backoff có giới hạn khi chập chờn.
- ACK sau ghi bền và cập nhật checkpoint gồm offset, độ dài, SHA-256 đoạn đối chiếu với nguồn. Sau sự cố xác minh lại vùng nghi ngờ trước tiếp tục. Với .part cũ thiếu checkpoint, đối chiếu prefix với nguồn, giữ riêng phần chưa xác minh. Không tự cắt hoặc xóa dữ liệu cũ. ACK cuối mất thì begin tìm bản hoàn tất, không thêm sự kiện kết thúc lần hai.
- Kiểm size, mtime và generation MediaStore nếu có trước/sau đọc. Nguồn đổi thì dừng, quét lại, không ghi lẫn. Giữ kiểm SHA-256 toàn tệp, EXIF/GPS, bản gốc, Motion Photo, trash, phone_deleted và cơ chế xem xét ảnh trùng. Nếu ổ đầy, sai kho, rút ổ hoặc mất điện, dừng ghi, xác minh đúng kho khi mở lại, đối soát phone_moves và checkpoint trước nhập. Không tự ghi đè bản có sẵn.
- Windows đăng ký sự kiện theo vòng đời kho, tiếp tục ở tray, tận dụng Run hiện có. Thoát hẳn không còn listener. Không hứa đồng bộ trước khi đăng nhập và mở kho.
- Android đăng ký USB_ACCESSORY_ATTACHED bằng activity và XML lọc manufacturer/model, kiểm UsbManager và quyền mỗi lần, tiếp nhận cả intent mới và phụ kiện đã cắm. USB_ACCESSORY_DETACHED hủy I/O, đóng descriptor và giải phóng wake lock. Không polling. Nếu hệ thống hiện hộp thoại, người dùng phải duyệt. Không dùng chuỗi accessory làm bằng chứng tin cậy.
- Android 10–11 thử attach và quyền, 12–13 kiểm giới hạn khởi chạy nền và thông báo, 14+ kiểm loại foreground service và quyền ảnh giới hạn. Ưu tiên khởi chạy từ activity được hệ thống mở hợp lệ. Khi bị chặn, hướng dẫn mở app. Đánh giá connectedDevice cho phiên USB thực sự đáp ứng điều kiện [8]. Giữ dataSync cho LAN, xử lý onTimeout và giới hạn nền tổng 6 giờ/24 giờ trên Android 15 với target 35 [9]. Không tự khởi chạy dataSync từ boot.
- Vuốt khỏi gần đây khác Force Stop. Thử Doze, tiết kiệm pin, HyperOS và khóa màn hình cả trước và sau lần mở khóa đầu tiên. Khi quyền, bộ nhớ hoặc chính sách ROM chặn, chờ mở khóa hoặc mở app, không lách hạn chế. Dừng worker USB khi không còn việc, giữ nguyên lựa chọn chạy nền LAN.

## 6. Migration, tương thích và giao diện

Đề xuất thêm bảng riêng qua migration có version trong Core/Sync, phối hợp Data/SchemaMigrator.cs trước khi mở listener. Không sửa hàng loạt JSON phones hoặc đổi khóa chính.

| Bảng dự kiến | Nội dung và ràng buộc |
|---|---|
| phone_preferences | device PK, alias, mode, autoUsb, resume, fallback, notify, authEpoch. Hồ sơ cũ giữ LAN, USB chờ bật lần đầu |
| phone_checkpoints | device, hash, source, offset 64 bit, length, chunkDigest, generation. Khóa duy nhất theo thiết bị, nguồn, hash và offset |
| phone_runs | runId PK, device, thời gian, byte đã ACK, danh sách đường đã dùng, kết quả. Chốt kết quả một lần theo runId |

Dừng ghi, sao lưu SQLite nhất quán bằng backup API gồm trạng thái WAL, cấu hình, phone.key được bảo vệ và staging tương ứng. Thử khôi phục trên bản sao. Kiểm dung lượng, chạy DDL và version trong transaction, đối chiếu integrity_check, foreign_key_check, số hồ sơ, quyền, album, nguồn, queue, lịch sử và offset. Lỗi thì rollback và không chạy listener trên schema dở. Không phục hồi snapshot cũ đè các tệp mới. Sau phát sinh dữ liệu, ưu tiên tắt USB và giữ DB mới. Khi hạ bản, giữ danh sách thu hồi và buộc cấp lại nếu có nguy cơ hồi sinh token. Trước khi bật lại USB phải đối chiếu checkpoint với thay đổi do PC cũ.

| PC / Android | Hành vi cần kiểm |
|---|---|
| Cũ / mới | HTTPS v2 cũ, không ép mở AOA hoặc gửi trường bắt buộc mới |
| Mới / cũ | QR, pin, bearer, album, resume và LAN như cũ. Không tự chuyển mode máy chưa bật USB |
| Mới / mới | Thương lượng tính năng, hai hướng ghép và đổi đường, dùng chung hồ sơ |

Giữ applicationId. So chứng thư bằng apksigner verify --print-certs với APK từng phân phối, kiểm nâng cấp đè trên máy thử. Không giả định cùng máy build là cùng khóa. Nếu debug và release khác chữ ký không tương thích, dừng nâng cấp tại chỗ, giữ bản cũ. Lập lộ trình ký ổn định, sao lưu khóa an toàn và phục hồi có duyệt trước mọi cài đặt làm mất dữ liệu. Không tự gỡ app.

**UI:** mở rộng Đồng bộ điện thoại và hàng đợi hiện tại. Mỗi thẻ có bí danh, model, mã, trạng thái USB và Wi-Fi, đường đang dùng, job, số ảnh/video, dung lượng và lần cuối. Cài đặt tích hợp chế độ ba lựa chọn, tự sao lưu khi cắm, tự tiếp tục, fallback, thông báo, đổi tên, khôi phục và thu hồi. Tiến trình dùng byte đã xác nhận, số xong/còn lại, tốc độ trung bình gần đây và ETA khi đủ mẫu. Hiển thị “Đang chuyển sang USB”, “Cần mở khóa”, “Thiếu driver” hoặc “Chờ ổ lưu trữ” đúng nguyên nhân. Có tạm dừng, tiếp tục, dừng. Một dòng lịch sử cho cả phiên Wi-Fi → USB → Wi-Fi.

## 7. Các giai đoạn và điều kiện chuyển bước

Tên file mới bên dưới chỉ là đề xuất. Đưa migration thử vào trước khi ghi dữ liệu mới. Giai đoạn 9 kiểm bản nâng cấp hoàn chỉnh.

| Phase và mục tiêu | Tái dùng → phần mới / phạm vi | Phụ thuộc và rủi ro | Nghiệm thu | Quay lui | Độ khó |
|---|---|---|---|---|---|
| 0. Khảo sát | PHONE_SYNC, mã và tests → tài liệu này | Sai lệch tài liệu cũ | Phân loại bằng chứng, chỉ ra điểm chặn | Sửa kế hoạch | Vừa |
| 1. PoC riêng | Chứng thư, token và kho thử → UsbProbe Windows, accessory activity thử Android | Duyệt kế hoạch, thiết bị thật, driver | Đạt cổng quyết định mục 8 | Dừng probe, rút cáp, kiểm MTP, giữ app cũ | Rất cao |
| 2. Hồ sơ | DeviceIdentity, PhoneStore.Pair, MainWindow.Phone → rebind, Keystore, preferences | 1 đạt, nguy cơ gộp nhầm, mất token | Reset giữ đúng ID, token cũ vô hiệu, hai máy trùng mã tách biệt | Tắt rebind, giữ thu hồi | Cao |
| 3. Tách lệnh | Lan, SyncService, PhoneHost → SyncTransport, PhoneCommands | 2, lệch wire format | Client/server cũ qua toàn bộ test LAN | Trở về adapter HTTP cũ | Vừa |
| 4. Tích hợp | Begin/Append/Commit, UploadBlock → UsbTransport, UsbAccessoryHost, checkpoint | 3, phân mảnh và mất ACK | Video >4 GiB đúng hash, resume sau lỗi | Tắt adapter, bảo toàn staging | Cao |
| 5. Tự chạy | MainActivity, manifest, SyncService, tray → accessory_filter.xml và watcher Windows | 4, ROM chặn chạy nền | Cắm lại tự chạy khi đủ quyền, không chạy lúc pause | Tắt watcher, giữ thủ công | Cao |
| 6. Chuyển đường | sessions, queue → ConnectionCoordinator hai phía | 5, tranh ghi | Đổi đường nhiều lần, một writer và một kết quả | Khóa một đường, chờ checkpoint | Cao |
| 7. UI và lịch sử | MainWindow.Phone.cs, PhoneHistory, MainActivity, Strings.cs → thẻ và phone_runs | 6, đếm trùng | Đúng số liệu và nút điều khiển cho từng máy | Ẩn điều khiển USB | Vừa |
| 8. Độ bền | PhoneSyncTests, PhoneBatchTests → giả lập transport, fault injection, đo tải | 7, HDD chậm và thiếu RAM | Ma trận mục 9 đạt, không mất dữ liệu | Tắt tối ưu gây lỗi, chạy lại chuẩn LAN | Cao |
| 9. Phát hành | Directory.Build.props, Gradle, scripts/build-local.ps1, build-release-zip.ps1, Setup, PHONE_SYNC → kiểm migration và ký | 8, khóa ký và tương thích | Cài mới, cập nhật, phục hồi trên bản sao đạt, PC/APK cùng phiên bản | Dừng phân phối, vô hiệu USB, dùng kế hoạch mục 6 | Cao |

## 8. Checklist PoC độc lập và quyết định Go/No-Go

Dùng kho tạm riêng, dữ liệu mẫu biết hash và thiết bị thử. Không đưa token thật vào công cụ thử. Với mỗi ca lưu OS/build, ROM, model, loại cổng/cáp, driver trước/sau, quyền đã cấp, kết quả, byte nhận, hash, lỗi và thao tác bắt buộc. Chưa đánh dấu đạt khi thiếu bằng chứng.

- [ ] 01. Windows 10/11 x64 sạch phát hiện thiết bị, đọc phiên bản AOA trước đổi mode.
- [ ] 02. Android nhận bộ lọc LocalVault và phân biệt PC đã ghim với PC lạ.
- [ ] 03. Gửi nhận hai chiều, tách ghép nhiều khung, kiểm timeout.
- [ ] 04. Tắt Wi-Fi và dữ liệu di động, vẫn ghép mới và truyền được.
- [ ] 05. USB Debugging tắt từ đầu, không cần root.
- [ ] 06. Không ADB, tethering hay dữ liệu đi qua MTP.
- [ ] 07. Ghép LAN trước rồi dùng USB cùng ID, chiều ngược lại cũng đạt. Thu hồi chặn cả hai.
- [ ] 08. Ảnh gốc khớp SHA-256, EXIF và GPS khi được cấp quyền.
- [ ] 09. Video trên 4 GiB qua mốc 2 và 4 GiB trên NTFS/exFAT. FAT32 phải báo không hỗ trợ trước ghi tệp quá giới hạn.
- [ ] 10. Rút cáp giữa chunk, sau flush, sau commit trước ACK. Không công bố tệp dở.
- [ ] 11. Cắm lại tiếp tục đúng checkpoint đã xác minh, không ghi nhận hai lần.
- [ ] 12. App chưa mở, đã vuốt khỏi gần đây và Force Stop thử riêng, ghi mỗi hộp thoại.
- [ ] 13. Khóa trước cắm và khóa giữa phiên, xác nhận không đọc dữ liệu khi chưa đủ quyền.
- [ ] 14. Khởi động lại PC và điện thoại, thử trước/sau đăng nhập, mở khóa, tray bật/tắt.
- [ ] 15. Rút/cắm lại khôi phục MTP thông thường, không thay đổi driver hoặc thiết lập ADB.
- [ ] 16. Máy Windows sạch thử tài khoản chuẩn và đánh giá yêu cầu admin ở cả hai lần mở. Không cài driver để biến ca thất bại thành đạt.

**Go tích hợp** khi có biên bản trên Xiaomi 14 Pro ưu tiên và cả hai Windows mục tiêu, hai bước mở USB thành công an toàn, ghép offline, xác thực, truyền và phục hồi đúng, MTP trở lại, tự chạy trong trạng thái đã cấp quyền bình thường. Phân loại riêng theo ROM và phiên bản Windows. Trường hợp hệ điều hành buộc xác nhận phải ghi rõ, chỉ phát hành với phạm vi đã kiểm. Nếu thường xuyên phải mở app, chưa đạt mục tiêu tự động. Chỉ đề xuất chế độ thủ công khi được duyệt lại.

**No-Go** nếu phải chiếm driver mặc định, không thể xác thực PC, sai hash, ghi chồng hoặc cần ADB/mạng. Giữ nguyên LAN, báo lỗi theo bước và dừng trước phase 2. Không tự đổi phương thức sao lưu.

## 9. Ma trận nghiệm thu và đo hiệu năng

| Nhóm | Kịch bản bổ sung | Tiêu chí đạt |
|---|---|---|
| Tăng dần | 10.000 ảnh qua cáp, thêm 20 qua Wi-Fi rồi đảo chiều | Chỉ 20 tệp mới truyền nội dung nếu 10.000 bản còn nguyên. Lượt kế tiếp 0 upload |
| Nhận diện | Hai máy cùng tên/model/8 ký tự đầu, cắm cùng hub, đổi cổng, phục hồi sau reset, từ chối ghép | Không trộn album, nguồn, queue, quyền hoặc lịch sử. Bí danh không bị Android ghi đè |
| Quyền | PC lạ, token sai, pin đổi, giả key, phát lại request cũ, revoke lúc ghi, quyền media bị thu hẹp | Từ chối trước khi lộ preview/nội dung. Không nhận commit mới sau thu hồi |
| Giao thức | Khung cụt, length âm/quá lớn, offset tràn, JSON sâu, tên đường dẫn độc hại, stall | Bộ nhớ bị giới hạn, đóng đúng phiên lỗi, không ghi ngoài kho |
| Chuyển đường | Chỉ USB, chỉ LAN, cả hai, rút/cắm liên tục, mất cả hai, pause rồi khởi động lại | Không có hai writer, không tự bỏ pause, tối đa một kết quả hoàn tất mỗi job |
| Sự cố | Đầy ổ, đổi ổ cùng ký tự, rút HDD, tắt tiến trình, mất điện trên môi trường thử, sửa nguồn, hỏng .part | Không ghi nhầm kho, không mất bản cũ, kiểm hash trước nhập và phục hồi đúng phần hợp lệ |
| Hồi quy | Album bị đổi volume, ảnh giống nhau cần xem xét, thùng rác, Motion Photo, preview, QR, LAN cũ, setup và rollback | Giữ chính sách dữ liệu hiện tại và tất cả kiểm thử cũ |
| Thiết bị | Xiaomi 14 Pro trước, Samsung, Oppo và Android tham chiếu, Android 10–11/12–13/14/15+, USB 2.0/3.x, hub, cáp sạc | Công bố tổ hợp đã thử, trạng thái không hỗ trợ rõ ràng, đo sạc và nhiệt |

**Phương pháp đo đề xuất, chưa phải kết quả.** Dùng cùng bộ 10k, 100k, 500k mục, video lớn và bộ hàng trăm GB trên HDD, SSD và ổ rời. Tách quét lạnh, quét không đổi, thêm 20, tải đầu, resume và hai máy đồng thời. Đo LAN hiện tại trước, lặp ít nhất ba lượt cùng cấu hình. Báo thời gian đến byte đầu, mục/giây, MiB/s theo byte ACK, p95 thời gian chunk và phản hồi UI, RAM đỉnh, CPU, GC, IOPS, độ sâu hàng đợi, số truy vấn, số hash, mức tăng DB/log/staging, số handle, nhiệt và pin. Không suy tốc độ từ nhãn USB.

- Ngưỡng đề xuất: không sai hash, không mất dữ liệu, không hoàn tất trùng, không upload lại tệp nguyên vẹn, không tăng handle theo số chu kỳ sau 100 lần tháo/cắm. Điều tra nếu trung vị LAN chậm hơn 10% so với mốc cùng máy, p95 UI vượt 200 ms hoặc RAM tiếp tục tăng qua các lần chạy. Chốt ngưỡng thông lượng sau PoC.
- Phân trang MediaStore theo khóa ổn định, tổng hợp album trước, chỉ nạp lô cần xử lý. Tận dụng Compare, thử JOIN theo lô và kiểm EXPLAIN QUERY PLAN trước khi thêm index. Không quét hash toàn kho mỗi lần. Dùng một chunk chưa ACK mỗi máy ban đầu, pool giới hạn toàn cục, một writer trên HDD, thử tăng cho SSD. Không giữ khóa ghi trong lúc chờ mạng.
- Hạ ưu tiên thumbnail, AI và index khi ổ bận. Theo dõi dung lượng dự phòng, giới hạn log chẩn đoán theo vòng, không tự xóa lịch sử người dùng. Dừng nhận khi staging vượt ngân sách, cho xem phần dở trước dọn. Đóng mọi stream, handle, task, callback và timer khi ngắt.

## 10. Bằng chứng và nguồn

- [x] Rà soát các đường code nêu ở mục 1 và cấu hình build hai nền tảng.
- [x] Chạy dotnet test tests/LocalVault.Core.Tests --no-restore --filter "FullyQualifiedName~Phone" -p:UseSharedCompilation=false -m:1. **11 đạt, 0 lỗi, 0 bỏ qua**, thời lượng runner 24 giây. PhoneBatchTests dùng 20.000 nguồn tổng hợp và kỳ vọng 95 upload. Đây là kiểm thử Core trên kho tạm, không đo USB hoặc tốc độ LAN.
- [x] Đối chiếu tài liệu giao thức, driver và Android bên dưới. PHONE_SYNC.md ghi các lần thử Android giả lập qua HTTPS từ trước, không tính là thử nghiệm mới.
- [ ] Chưa chạy PoC, Android thật, USB, migration, thử ký nâng cấp, đo tải lớn hay nghiệm thu toàn ứng dụng trong đợt này.

1. [AOSP · AOA 1.0, control transfer, endpoint và giới hạn MTP](https://source.android.com/docs/core/interaction/accessories/aoa)
2. [Android · USB accessory, intent, quyền, bộ đệm và ngắt kết nối](https://developer.android.com/develop/connectivity/usb/accessory)
3. [Microsoft · Tự động gắn WinUSB](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/automatic-installation-of-winusb)
4. [Microsoft · Cài WinUSB và catalog ký](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/winusb-installation) và [CM_Register_Notification](https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_register_notification)
5. [libusb · Driver Windows](https://github.com/libusb/libusb/wiki/Windows)
6. [Android · ANDROID_ID](https://developer.android.com/reference/android/provider/Settings.Secure#ANDROID_ID) và [ký ứng dụng](https://developer.android.com/studio/publish/app-signing)
7. [Android · Keystore](https://developer.android.com/privacy-and-security/keystore)
8. [Android · Loại foreground service](https://developer.android.com/develop/background-work/services/fgs/service-types) và [giới hạn khởi chạy nền](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start)
9. [Android · Thời hạn foreground service](https://developer.android.com/develop/background-work/services/fgs/timeout)

**Phạm vi khuyến nghị:** chỉ đưa USB trực tiếp, phục hồi hồ sơ và điều phối hai đường vào 2.0.5 khi qua PoC. Giữ kho vật lý và giao thức LAN hiện tại. Việc đầu tiên sau duyệt là thử GET_PROTOCOL trên máy sạch, trước khi đầu tư UI, migration hay đóng gói.

## 11. Mốc bàn giao sau khi khôi phục phiên làm việc — 24/12/2026

Phần trên là kế hoạch ban đầu; mục này cập nhật tiến độ thực tế. Giữ nguyên tiêu chí Go/No-Go tại mục 8, không coi PoC đã đạt chỉ vì kiểm thử mô phỏng thành công.

**Mốc hiện tại: Phase 1 — chờ kiểm thử phần cứng.** HEAD vẫn là `0abce84`, phiên bản chính vẫn 2.0.0. Mã PoC độc lập nằm trong `usb-poc/` và chưa được commit; không có thay đổi tracked trong ứng dụng chính. Xem `usb-poc/README.md` để chạy thử.

| Hạng mục | Bằng chứng / trạng thái |
|---|---|
| Bước GET_PROTOCOL | Kết quả cũ còn lưu tại `publish/usb-poc/probe-result.txt`: Xiaomi 14 Pro `18D1:4E11 [WINUSB]`, `GET_PROTOCOL OK, AOA 2`. Điều kiện chọn chế độ USB lúc đó chưa được xác minh lại. |
| Bản thử Windows / Android | Đã có `publish/usb-poc/pc/LocalVault.UsbProbe.exe` và `publish/usb-poc/LocalVault-USB-Test-2.0.5.apk`. APK thử có applicationId riêng, không thay app chính. |
| Mô phỏng | README PoC ghi nhận lần trước đã đạt TLS, ghép, ping, resume, hash, dedup, revoke qua pipe. Chạy lại trong phiên này bị từ chối quyền tại `VaultConfig.Save` khi đổi tên tệp cấu hình tạm. 11 kiểm thử Phone cũng bị chặn ở thao tác kho tạm; không được tính là kết quả hồi quy đạt hay là bằng chứng lỗi nghiệp vụ. |
| USB hiện tại | Liệt kê thiết bị trực tiếp trong phiên mới thấy Xiaomi `2717:FF48 [WUDFWpdMtp]` và composite cùng VID/PID; không thấy `18D1:4E11` hoặc `18D1:2D00`. Lệnh probe mã cũ không tìm được ứng viên duy nhất. Chưa biết chính xác chế độ điện thoại lúc thử thành công trước đó. |
| START → accessory → bulk → TLS | Chưa có biên bản thực tế. Chưa kiểm chứng truyền ảnh/video, offline, >4 GiB, rút/cắm lại, khóa màn hình, khởi động lại hoặc Windows sạch. |

**Việc tiếp theo theo thứ tự:**

1. Xác nhận APK thử đã được cài trên Xiaomi và xác định lại điều kiện USB lúc xuất hiện `18D1:4E11` bằng liệt kê đọc-only. Không bật USB Debugging, ADB, tethering, không sửa driver. Nếu chỉ có MTP/composite mặc định và không mở được GET_PROTOCOL, ghi nhận điểm chặn của mục 2, không ép START.
2. Khi đúng interface WinUSB đã xuất hiện và chỉ có một điện thoại thử, người dùng chạy `publish/usb-poc/Test-Xiaomi.cmd`, chọn Y; lưu kết quả START, nhận lại thiết bị AOA và bulk endpoint. Script đã được bổ sung kiểm tra trước khi START để báo rõ khi thiếu interface dự kiến.
3. Nếu bulk thành công, so toàn bộ SHA-256 chứng thư trên hai màn hình, thực hiện ping và truyền một tệp thử nhỏ; nếu thành công mới tiếp tục thử offline, resume, video lớn và các mục còn lại trong checklist.
4. Chưa tích hợp Phase 2–9, chưa tăng version, chưa sửa schema hoặc dữ liệu kho thật trước khi có quyết định Go dựa trên phần cứng.

### 11.1. Kết quả kiểm tra sau khi cài APK thử

- Người dùng xác nhận đã cài APK thử bằng ADB theo yêu cầu riêng cho bước cài đặt, không dùng ADB để truyền dữ liệu sao lưu.
- `pnputil /enum-devices /deviceid "USB\VID_18D1&PID_4E11" /properties` xác nhận interface WinUSB cũ có `DEVPKEY_Device_DeviceDesc = ADB Device`, compatible ID `USB\Class_FF&SubClass_42&Prot_01` và cấu hình `ADB.NT`. Do đó kết quả GET_PROTOCOL AOA 2 trước đó **chỉ chứng minh điện thoại trả lời lệnh trên interface ADB; không đạt điều kiện không cần USB Debugging**.
- Sau khi người dùng báo cài xong, `pnputil /enum-devices /connected /bus USB` thấy Xiaomi `2717:FF40`, class WPD, driver `wpdmtp.inf`, còn interface ADB cũ ở trạng thái Disconnected. UsbProbe không thấy interface WinUSB của điện thoại.
- Đã bỏ nhánh START qua `18D1:4E11` khỏi `Test-Xiaomi.cmd` để tránh dùng nhầm ADB làm bằng chứng USB độc lập. Không đổi driver hoặc gọi ADB trong bài thử.
- **Điểm chặn Go/No-Go:** chưa tìm được interface Windows mặc định không phải ADB để gửi GET_PROTOCOL/START. Chỉ thực hiện kiểm tra đọc-only với các chế độ USB hợp lệ, Debugging tắt; nếu vẫn chỉ có MTP hoặc không có interface WinUSB phù hợp thì dừng USB theo điều kiện No-Go của kế hoạch. Không tích hợp Phase 2–9.

### 11.2. Kết quả cuối của bước mở USB ban đầu trên Xiaomi 14 Pro

Người dùng đã tắt USB Debugging, chọn chỉ sạc/không truyền dữ liệu, rút/cắm lại và chạy `publish/usb-poc/Check-USB-NoDebug.cmd` bằng quyền thông thường ngoài môi trường giới hạn. File `publish/usb-poc/probe-nodebug-result.txt` lúc 13:55 ngày 24/12/2026 ghi nhận `2717:FF40 [WUDFWpdMtp]`; cả bốn interface mở được handle nhưng `WinUsb_Initialize` đều trả `Incorrect function (1)`. Khác lỗi CreateFile 5 khi chạy trong môi trường giới hạn, lần này điểm chặn là khởi tạo WinUSB trên interface đang dùng driver MTP. Không thực hiện được GET_PROTOCOL khi Debugging tắt; chưa gửi START, không thay driver.

**Quyết định: No-Go cho tích hợp USB v2.0.5 theo các ràng buộc hiện tại trên tổ hợp Xiaomi 14 Pro và Windows đã thử.** Không dùng kết quả AOA 2 qua interface ADB để tính đạt. Không suy rộng sang mọi ROM, điện thoại hoặc Windows khác; Windows sạch 10/11 và phần accessory sau START vẫn chưa được kiểm chứng. Giữ nguyên LAN, mã PoC riêng, phiên bản chính và dữ liệu. Chỉ tiếp tục khảo sát PoC nếu có điểm vào USB mặc định không qua ADB/MTP hoặc thay đổi yêu cầu được người dùng phê duyệt; không tự đổi driver, bật Debugging hoặc thay phương thức sao lưu.

### 11.3. Kiểm tra bổ sung các chế độ USB của Xiaomi (Debugging tắt)

Sau khi người dùng xác nhận chọn File: `2717:FF40`, WPD, `wpdmtp.inf` / `WUDFWpdMtp`, giống lần kiểm tra WinUsb_Initialize ở mục 11.2. Sau khi chọn Photo: `2717:FF10`, WPD, vẫn `wpdmtp.inf` / `WUDFWpdMtp`. Không thấy interface WinUSB bổ sung ở cả hai chế độ. Chế độ Photo mới kiểm tra liệt kê thiết bị và driver, chưa chạy lại WinUsb_Initialize ngoài môi trường giới hạn. Không có bằng chứng về điểm vào AOA mới, quyết định No-Go cho backend WinUSB mặc định trên tổ hợp này vẫn giữ nguyên.

## 12. Hướng triển khai mới được người dùng đồng ý: MTP/WPD — 24/12/2026

Mục tiêu thực tế: LocalVault Sync Android bổ sung phương thức USB bên cạnh Wi-Fi; điện thoại đã liên kết thì khi cắm cáp và Android cấp quyền truyền tệp, LocalVault PC tự nhận diện và sao lưu. Không yêu cầu USB Debugging trong vận hành. ADB chỉ có thể dùng tạm để cài APK phát triển theo yêu cầu người dùng, tắt trước khi nghiệm thu USB.

- Thay điều kiện loại trừ MTP của kế hoạch ban đầu bằng backend USB đọc qua Windows Portable Devices. Giữ mã `usb-poc` AOA và kết quả No-Go riêng, không thay driver. Không chuyển sang tethering hoặc dùng ADB để sao lưu.
- Giữ hồ sơ, album, pause, lịch sử, staging, SHA-256 và chống trùng dùng chung với LAN. Không mặc định tin tên máy, ID USB hay tệp định danh công khai. Nghiên cứu liên kết một lần có xác nhận và ánh xạ thư mục; không đưa bearer vào bộ nhớ chia sẻ. Marker nếu dùng phải là dữ liệu công khai, không phải bằng chứng xác thực độc lập.
- PoC mới tại `mtp-poc/`: phát hiện thiết bị qua Windows Shell/WPD, đọc đúng một tệp mẫu do người dùng chọn, lưu riêng, đo byte/giây và SHA-256 đích. Shell copy là phép thử khả thi ban đầu, không phải API stream sản xuất và không chứng minh hash nguồn, resume hay xác thực hai phía. Sau khi đạt, thử adapter WPD `IPortableDeviceResources::GetStream`, đối chiếu hash nguồn từ Android, chuyển đường tại ranh giới tệp trước; mid-file resume chỉ bật nếu driver hỗ trợ và kiểm thử đạt.
- Tiến độ: Windows Shell đã thấy Xiaomi 14 Pro ở chế độ Photo; truy vấn thư mục trả 0 mục trong phiên giới hạn. Bản thử PowerShell đã qua kiểm tra parser, chưa sao chép tệp thật. Người dùng cần chọn File, mở khóa và thử một tệp mẫu; lưu kết quả dưới `publish/mtp-poc/ProbeData/last-result.txt`. Không nâng version, không thay schema hoặc sửa Android chính trước khi xác minh bước đọc.
- Kiểm tra kế tiếp: khi Shell COM chạy từ môi trường giới hạn, Windows hiển thị `You do not have permission to access this device` và không liệt kê bộ nhớ. Người dùng xác nhận mở Xiaomi/DCIM được trực tiếp trong File Explorer. Như vậy quyền truy cập MTP thông thường hoạt động với tài khoản người dùng, còn probe trong môi trường giới hạn bị chặn. Tiếp tục chạy PoC từ Windows bình thường, không cần quyền admin; chưa coi là đã truyền tệp hoặc đo được tốc độ.

### 12.1. Kết quả MTP thực tế và bước WPD stream

- Người dùng chỉ định một video từ thư mục Camera và chạy thử `Copy-Selected-Video.cmd` ngoài môi trường giới hạn. `publish/mtp-poc/ProbeData/selected-result.txt` xác nhận sao chép đủ **682.752.320 byte trong 19,44 giây, trung bình 35,12 MB/s** (gồm thời gian chờ xác nhận hoàn tất Shell). SHA-256 bản nhận: `FF89BD67985D5D178300A82A510E215012800538D0F4D4002E6AC43027967B70`. Chưa có hash độc lập từ Android; kết quả chỉ chứng minh MTP đọc tệp và kiểm kích thước. Không phải tốc độ cực đại của cáp.
- Đã xây dựng `mtp-poc/pc` (.NET 10 Windows x64) thử WPD COM trực tiếp: liệt kê thiết bị, mở yêu cầu quyền đọc, tìm đường dẫn mẫu, đọc `IPortableDeviceResources::GetStream` với bộ đệm giới hạn, ghi .part và xác minh hash stream, hash trên đĩa và hash bản Shell trước khi đổi tên. Không sử dụng lệnh ghi/xóa trên điện thoại. Chưa phải adapter sản xuất; kiểm tra đủ mtime/generation, resume và cancellation cần làm tiếp.
- Build/publish thành công; lệnh `list` nhận đúng Xiaomi 14 Pro. Khi mở dữ liệu từ phiên giới hạn, WPD trả `E_ACCESSDENIED (0x80070005)`. Bản chạy ngoài môi trường giới hạn `publish/mtp-poc/Copy-WPD-Stream.cmd` đã chuẩn bị, nhắm đúng tệp người dùng chỉ định và hash bản Shell, ghi `ProbeData/wpd-stream-result.txt`. Chờ kết quả trước khi tích hợp vào ứng dụng chính.

### 12.2. Go cho lớp đọc USB WPD, chưa nghiệm thu tính năng hoàn chỉnh

- Người dùng chạy WPD stream ngoài sandbox thành công lúc 14:25 ngày 24/12/2026. Biên bản `publish/mtp-poc/ProbeData/wpd-stream-result.txt`: **682.752.320 bytes / 19,20 s = 35,55 MB/s**, bộ đệm 262.144 byte theo đề xuất driver. SHA-256 stream, bản ghi đĩa và bản Shell trước đó đều khớp `FF89BD67985D5D178300A82A510E215012800538D0F4D4002E6AC43027967B70`. Hai lần đọc độc lập qua MTP khớp; chưa có hash trực tiếp từ MediaStore Android. Chưa đo link speed và chưa kiểm thử >4 GiB hoặc rút cáp.
- Đã tạo module `src/LocalVault.Wpd`, tham chiếu trong solution, App và PoC. Module chỉ đọc: liệt kê WPD USB, mở session yêu cầu GENERIC_READ, phân trang, đọc tên/ID phiên/persistent ID/kích thước/dấu mtime thô, resolve path không chọn nhầm khi trùng, copy stream bộ đệm hữu hạn, SHA-256, kiểm metadata trước/sau. Không tự dùng PnP ID làm danh tính. Cancellation giữa lượt I/O, chưa đảm bảo ngắt ngay lời gọi COM đang block. Build module và PoC đạt, `library-list` nhận Xiaomi; chưa nghiệm thu phần stream của module refactor trên USB thật. CLI cũ vẫn giữ nguyên đường đọc đã thử để đối chiếu.
- `dotnet build src/LocalVault.App -p:UseSharedCompilation=false -p:NuGetAudit=false -m:1` đã hoàn thành với 0 warning, 0 error (20 giây); chưa chạy hồi quy ứng dụng đầy đủ. App chỉ tham chiếu module, không kích hoạt sao lưu USB.
- Bước tiếp: xác nhận liên kết USB vào hồ sơ `phones.id` hiện có bằng thao tác người dùng, thiết kế manifest/mapping MediaStore ID ↔ WPD path không chứa bí mật, cùng khóa ghi với LAN, import vào kho thử qua PhoneStore, kiểm dedup, pause, revoke, rút cáp, rồi mới bật auto backup và thêm tùy chọn Android. Không kích hoạt listener USB hoặc tự nhập dữ liệu vào kho thật ở mốc này.

### 12.3. Bản tích hợp MTP/WPD đầu tiên (dev, 24/12/2026)

- Người dùng đã đồng ý bắt đầu phát triển hai ứng dụng sau PoC. Giữ nguyên version 2.0.0 trong mã và APK; chưa phát hành, chưa commit/push.
- Android: thêm Chỉ Wi-Fi / Tự động ưu tiên USB / Chỉ USB. Sau ghép Wi-Fi, app xuất descriptor HMAC vào Download/LocalVault/usb-link.json qua MediaStore, không chứa bearer token. Chỉ USB chặn gửi media bằng LAN; cấu hình vẫn có thể trao đổi qua Wi-Fi. PC phải xác nhận thiết bị vật lý một lần; hồ sơ được lưu với locator WPD đã băm, installation ID và profile. Descriptor tĩnh có thể bị sao chép; không coi là xác thực hai chiều, không chống replay như TLS.
- PC: thêm Liên kết USB/Sao lưu USB/Hủy liên kết USB, nhận WM_DEVICECHANGE, quét WPD khi khởi động/khi cắm, chỉ chạy cho liên kết đã duyệt. Đọc các album đã chọn trên bộ nhớ trong, ghi staging theo stream, SHA-256, tái sử dụng PhoneStore Begin/Commit, chống trùng theo hash và alias giữa WPD/LAN, khóa ghi cùng hồ sơ. Không ghi/xóa nguồn qua WPD. Tạm dừng và thu hồi hủy lượt đọc; nếu driver COM block thì không bảo đảm ngắt tức thì. Tệp dở USB giữ ở staging, chưa resume giữa tệp. Chưa hỗ trợ thẻ SD/volume khác và đường dẫn MTP khác ngôn ngữ.
- Build PC 0 warnings/0 errors; Android assembleDebug offline thành công với cache đọc và thư mục tạm riêng, có cảnh báo API deprecated/SDK XML. APK xác minh chữ ký bằng apksigner trùng bản debug 2.0.0 hiện có. 5 test descriptor và 1 test tích hợp kho thử USB->LAN/dedup đều pass, môi trường sandbox cần LOCALVAULT_TEST_ROOT trỏ workspace cho fixture.
- Bản thử nằm trong publish/usb-mtp-dev: LocalVault-Sync-USB-dev.apk, Install-Android.cmd (adb -d install -r, không gỡ app), Launch-PC-Test.cmd (mở kho Vault-Test độc lập; không dùng kho thật). ADB chạy từ sandbox vẫn không mở được daemon, nên chưa cài APK lên máy thật. Ghép kho thử có thể thay ghép nối đang dùng trên Android; cần xác nhận bước này trước.
- Chưa nghiệm thu: xác minh descriptor thật xuất hiện qua MTP, WPD module đọc thật, PC tự nhận khi cắm lại, trạng thái/pause/revoke, lỗi rút cáp, hash độc lập Android, tệp >4 GiB, tính nhất quán danh sách album/remaining và an toàn khi tắt Wi-Fi. Chỉ thử với album mẫu trong kho thử trước khi chấp nhận chạy kho thật. Không cam kết chuyển giữa hai đường truyền trong lúc đang copy một tệp.

- Hồi quy bổ sung: toàn bộ nhóm PhoneSyncTests + UsbLinkDescriptorTests chạy với LOCALVAULT_TEST_ROOT trong workspace: 16/16 pass, 0 fail. Chưa đại diện cho thử nghiệm driver MTP/thiết bị thật.
- Chuẩn bị cập nhật bản thử hiện có `K:\LocalVault-MapTest` (không phải `K:\LocalVault`): script `publish/usb-mtp-dev/Update-K-Test-And-Android.cmd` gọi PowerShell kiểm tra app đã thoát, sao lưu và xác verify SHA-256 các tệp app thay đổi, chỉ ghi thư mục app, cài APK bằng `adb -d install -r`, ghi deploy log. Parser pass. Sandbox không có quyền ghi K và daemon ADB vẫn lỗi, nên đang chờ người dùng chạy script từ Explorer; chưa xác nhận đã deploy.
- Deploy ngoài sandbox thành công theo `publish/usb-mtp-dev/deploy-20261224-144919-668.txt`: cập nhật 21 tệp app ở K:\LocalVault-MapTest, sao lưu binaries vào backups\usb-dev-app-20261224-144919-668; ADB streamed install Success. SHA-256 App.dll, Core.dll, Wpd.dll trên ổ K khớp bản build. Người dùng xác nhận đã mở app; tiếp theo ghép hồ sơ thử và bật USB, chưa xác nhận sao lưu thực tế.

### 12.4. Sửa ghép nối USB độc lập (24/12/2026)
- Người dùng xác nhận USB và Wi-Fi phải ghép nối độc lập; cùng mã thiết bị, hồ sơ, album và lịch sử. Bỏ điều kiện phải có token/profile/pin LAN mới được tạo descriptor.
- Android marker v2: ECDSA P-256 khóa riêng Android Keystore, public key + payload + chữ ký. Không dùng token LAN, không ghi khóa riêng. Mã fingerprint 16 hex được hiển thị ở Android và PC để người dùng đối chiếu khi liên kết lần đầu. Marker tĩnh vẫn có thể replay, không tuyên bố TLS hoặc challenge-response; PC pin key digest, locator và installation. Descriptor v1 cũ phải xuất lại bằng chọn chế độ USB.
- PC: tạo hồ sơ USB mới với token LAN NULL; ghép QR Wi-Fi sau dựa trên DeviceKey và xác nhận hồ sơ cũ, không thay album/lịch sử. USB scan có identity kho riêng, không phụ thuộc việc Kestrel LAN khởi động thành công. Mất chứng chỉ LAN không thu hồi USB đã liên kết độc lập; thu hồi thiết bị vô hiệu USB. PC quét metadata folder WPD, tạo album external_primary/<path>/ cùng ID MediaStore, không đọc media chưa chọn. Hỗ trợ bộ nhớ trong như PoC, chưa nghiệm thu phân loại folder WPD trên Xiaomi thật.
- Cấu hình chung có nguồn sự thật tại PC. USB-only cho phép chọn thư mục trên PC và sao lưu độc lập; chưa có kênh cấu hình/tiến độ PC->Android qua MTP đọc-only. Android có thể đồng bộ cấu hình khi kết nối LAN riêng về sau; không tuyên bố đồng bộ giao diện hai chiều offline.
- Build PC 0 warning/0 error, Android assembleDebug thành công (cảnh báo SDK/API deprecated), APK chữ ký cùng bản đã cài. 19/19 test PhoneSyncTests + UsbLinkDescriptorTests, gồm USB-first -> Wi-Fi, Wi-Fi-first -> USB, chặn khóa sai/locator sai, revoke, mất token LAN, giữ cấu hình chung. Chưa thử live. Đã thay APK dev tại publish/usb-mtp-dev/LocalVault-Sync-USB-dev.apk; dùng lại Update-K-Test-And-Android.cmd để cập nhật K:\LocalVault-MapTest và điện thoại. Phiên này chưa deploy lên K/Android.

### 12.5. PoC kênh điều khiển hai chiều (24/12/2026)
- Người dùng đồng ý phát triển điều khiển USB hai chiều. Trước tiên xác minh driver/MediaStore có hỗ trợ PC cập nhật object app sở hữu và Android đọc lại bằng URI gốc hay không; không dựa vào giả định WPD ghi được trên mọi MTP device.
- Source: mtp-poc/control-android (APK độc lập vault.usbcontrolprobe, không mạng/không media permissions), mtp-poc/diagnostic, WpdReadSession.ReplyToControlProbe (phiên ghi chỉ dành cho PoC, giới hạn tệp Download/LocalVault/usb-control-probe-<32 hex>.txt có nội dung magic+nonce+REQUEST khớp đầy đủ; chỉ sửa payload cố định cùng độ dài, không ghi marker/ảnh/video, không xóa file). PC ghi WPD GetStream STGM_WRITE, Commit, đóng phiên và readback; Android đọc URI app tạo, không dựa vào tên path tùy ý.
- Build APK và diagnostic thành công, APK được ký riêng (không cài đè LocalVault Sync). Chưa chạy trên Xiaomi. Scripts: publish/usb-mtp-dev/Install-USB-Control-Test.cmd và Check-USB-Control.cmd, log usb-control-result.txt. Nếu WPD không hỗ trợ ghi in-place hoặc Android không đọc được kết quả qua URI, cần thử phương án mailbox tạo tệp điều khiển riêng và quyền SAF giới hạn thư mục, không chuyển sang quyền all files. Chưa tích hợp lệnh nghiệp vụ/polling vào app chính trước Go/No-Go.
- PoC 12.5 thực tế: mở WPD ghi thành công trong 22ms, tìm request 65ms; GetStream STGM_WRITE lỗi 0x80070057. Content2 UpdateObjectWithPropertiesAndData mở stream thành công ~100ms nhưng ghi/commit kết thúc COMException 0x802A0006. Chưa chứng minh được cập nhật in-place. Đã thêm create-only response, ghi log Write/Commit rõ ràng, không sửa request; APK probe 1.1 bổ sung SAF chỉ đọc chính xác Download/LocalVault (không cấp thư mục khác), đọc reply nonce tương ứng. Build cả hai pass. Chờ thử create-only PC trước khi cài APK kiểm tra SAF.
- Kết quả create-only trên Xiaomi thực tế (15:21:19, usb-control-result.txt): request tìm 76ms, mở CreateObject stream 96ms, Write 102ms, Commit 130ms, PC đọc lại đúng nội dung 159ms, toàn lượt 167ms; REPLY_MODE=NEW_FILE. PC->thiết bị tạo tệp thành công. Còn xác nhận Android đọc tệp khác owner bằng SAF thư mục giới hạn; APK probe 1.1 đã build, cài đè giữ URI/nonce, không tạo lại yêu cầu.

### 12.6. Tích hợp điều khiển trong ứng dụng chính - 24/12/2026
- Người dùng yêu cầu giảm tối đa kiểm thử thủ công; dừng PoC rời sau khi đã xác minh PC tạo tệp phản hồi WPD và đọc lại đúng trong 167ms. Android SAF đọc phản hồi khác owner chưa có kết quả xác nhận độc lập từ người dùng; không tuyên bố nghiệm thu.
- Tích hợp initial control mailbox: marker v2 mở rộng signed control seq/revision/pause/selections/scan, PC kiểm tra binding và scope, SQLite lưu ack chống lặp và từ chối revision cũ. PC trao đổi config/status/tiến độ bằng tệp usb-state-<installation>-<stamp>-<nonce>.json mới, ký ECDSA khóa PC riêng được bảo vệ DPAPI; chỉ WPD create-only trong Download/LocalVault, kiểm tra hash marker trước khi ghi và đọc lại đúng byte. Không ghi đè/xóa media. Mailbox tối đa 8 tệp; Android SAF cấp quyền đúng thư mục, pin fingerprint PC bằng xác nhận một lần và dọn tệp trạng thái cũ đã xác thực, không xóa tệp khác.
- PC quét control mỗi 2 giây chỉ trong khi WPD nhận thiết bị đã liên kết, đồng thời xử lý tại ranh giới tệp. Android foreground đọc snapshot, gửi edits, hiển thị trạng thái và tốc độ từ PC. Khi đang stream tệp lớn, chưa đảm bảo pause hoặc tiến độ realtime giữa tệp; ưu tiên không mở luồng ghi đối kháng với stream đang hoạt động. Có thể cần chờ đến ranh giới tệp. Nếu PC và Android sửa chung một lúc, revision cũ bị từ chối, trạng thái PC là nguồn sự thật.
- Kết quả: PC build 0 warning/error, Android assembleDebug thành công, APK chữ ký khớp bản thử hiện cài. 20/20 test PhoneSyncTests + UsbLinkDescriptorTests gồm lệnh USB duplicate/stale revision. Bản tích hợp đã cập nhật file APK/build tại publish/usb-mtp-dev; chưa deploy vào K hay điện thoại ở lượt này. Chỉ thực hiện một lượt nghiệm thu tích hợp sau khi cập nhật, không tiếp tục yêu cầu chạy các công cụ PoC riêng. Chưa nâng version/commit/push.

### 12.7. Sửa lỗi không nhận album sau khi liên kết USB - 24/12/2026
- Nhật ký kho K:\LocalVault-MapTest ghi USB đã liên kết lúc 15:36:22, quét gián đoạn COMException lúc 15:36:41; hồ sơ hoạt động có 0 album. Chưa xác định được chính xác đối tượng WPD gây lỗi.
- Android lấy metadata ảnh/video nội bộ từ MediaStore (ID album trùng Wi-Fi), gửi catalog đã ký trong marker USB v2; giới hạn kích thước và số album, không đọc nội dung ảnh/video, không cần Wi-Fi hoặc SAF để gửi catalog. PC xác minh chữ ký, cập nhật catalog, giữ selection cũ. Android refresh foreground và khi cấp quyền; cần quyền đọc toàn bộ ảnh/video để catalog đủ.
- WPD dự phòng bỏ qua metadata/thư mục con không truy cập được và ghi log, tách truy vấn tên khi tìm đường dẫn, fallback nhóm thuộc tính cơ bản nếu truy vấn đầy đủ lỗi. Import không báo thành công nếu album có media nhưng không đọc thấy tệp; lỗi ghi HRESULT. Luồng backup thật vẫn dùng WPD/MTP, không ADB.
- Build PC thành công 0 warning/error; Android assembleDebug thành công (cảnh báo Gradle/SDK có sẵn); 21/21 test PhoneSyncTests và UsbLinkDescriptorTests đạt, bao gồm catalog đã ký, trùng ID/volume sai, giữ lựa chọn. APK mới xác minh chữ ký khớp APK dev cũ, staging tại publish/usb-mtp-dev. Chưa triển khai vào ổ K hoặc điện thoại trong lượt này; cần chạy updater hiện có một lần và xác minh album hiện trên PC, sao lưu thực tế. Không đổi version, không commit/push.

### 12.8. Đối chiếu lại working tree và demo một ảnh trên Xiaomi 14 Pro

Mốc HEAD 0abce84. Mục 12.1–12.7 là nhật ký các lần thử trước. Working tree khi tiếp nhận có PortableShellDemo (Shell.CopyHere), marker v1 ký ECDSA, PhoneStore và UI nhập một tệp. Không tìm thấy adapter WPD GetStream, mailbox hai chiều hay xử lý cắm cáp như mô tả trước. Không dùng kết quả lịch sử để nghiệm thu mã hiện tại.

- Đã sửa dấu / cuối RELATIVE_PATH (19/19 album của bản descriptor lưu trước có dấu này), giới hạn tìm marker trong Internal shared storage/Download/LocalVault trên USB, dùng PhoneStore.ImportUsbStream thay cho nhập kéo thả, kiểm kết quả và tạo thumbnail độc lập LAN. Android sửa chế độ Chỉ USB, hiển thị mã đối chiếu và bỏ xuất marker khi chạy Wi-Fi. Marker cũ có thể còn trên bộ nhớ chung.
- Máy thật qua trình kiểm tra cục bộ artifacts/usb-demo/live-check, dùng cùng PortableShellDemo và PhoneStore. Chữ ký hợp lệ, khóa và installation trùng bản lưu trước. DCIM/Camera có 1.416 mục, 1.302 ảnh nhận diện theo phần mở rộng, tất cả có kích thước. Chỉ đọc nội dung một ảnh nhỏ nhất 119.414 byte. SHA-256 bản sao MTP trên PC trùng tệp trong kho. Nhập lại cùng bản sao vẫn 1 media và 1 nguồn. Mở lại SQLite quick_check ok, hash khớp. App mở lại kho demo, tạo 1 thumbnail. Không ghi lên điện thoại, không ADB, không thử kho thật.
- Mở kết quả bằng artifacts/usb-demo/Open-Verified-Demo.cmd hoặc tạo kho mới bằng New-USB-Demo.cmd. Trong Đồng bộ điện thoại chọn Nhập một tệp qua USB. Các tệp artifacts là kết quả cục bộ, không đưa dữ liệu riêng vào Git. Build lại PC bằng dotnet build src/LocalVault.App -m:1 -o artifacts/usb-demo/pc-preview khi đã thoát demo. APK debug build offline, chưa cài. 29/29 test PhoneSyncTests và UsbLinkDescriptorTests đạt với LOCALVAULT_TEST_ROOT trỏ thư mục thử trong workspace.
- Chưa thử thao tác nhập qua toàn bộ hộp thoại WPF, APK mới, hash độc lập phía Android, xác thực hai chiều, tự động khi cắm, resume, rút cáp hoặc chuyển Wi-Fi. Shell tạm sao chép cả tệp rồi đọc lại vào staging, cần dung lượng trống. Đây là demo thủ công, chưa nghiệm thu 2.0.5.

### 12.9. Hai đường truyền dùng chung một hồ sơ trong cùng kho

Bản pc-shared thay luồng nhập một tệp của 12.8 bằng Liên kết USB → Thư mục → Lưu lựa chọn → Sao lưu USB. Ghép Wi-Fi dùng lại QR và cơ chế duyệt hồ sơ cũ. Không sao chép cấu hình Wi-Fi vào marker. DeviceKey dùng tìm hồ sơ, liên kết USB kiểm chữ ký, khóa, installation và locator. Cùng PhoneStore, Configure, trạng thái pause, lịch sử, khóa ghi, Begin/Append/Commit và chống trùng. Giữ cả hai mã nguồn để Compare, loại số đếm USB trùng tên, album và hash với LAN. Tạo chứng thư LAN không thu hồi hồ sơ USB. Không yêu cầu đổi USB Debugging khi dùng demo.

Kiểm thử mô phỏng trên kho tạm 31/31 đạt, có hai thứ tự ghép, giữ lựa chọn, lịch sử, pause, kiểm liên kết và đếm trùng. Build PC và APK debug offline thành công. Chưa thử bản này trên điện thoại, chưa cài lại APK. Chỉ dùng kho demo. Cấu hình kho thật không chuyển sang demo. Lưu ý album Camera có thể đã được chọn bởi demo một tệp cũ. Kiểm tra danh sách trước khi xác nhận sao lưu. USB vẫn đọc lại qua Shell từng tệp, tạm dừng ở ranh giới tệp, chưa tự chuyển đường hoặc cập nhật ngược Android qua USB. Cửa sổ demo cũ nếu còn mở cần đóng trước khi mở lại bằng Open-Verified-Demo.cmd.

### 12.10. Bản pc-connect, thử offline

Chế độ USB + Wi-Fi trên APK debug cho phép công bố marker và dùng LAN đã ghép. PC trả usbActive và usbProgress qua /config, Android chờ khi USB đang nhập rồi đối chiếu lại qua LAN. Chưa có kênh ngược chỉ qua cáp. Trong demo, WM_DEVICECHANGE và lúc khởi động kích hoạt quét locator, chỉ hiển thị trạng thái cắm cáp. Vẫn kiểm marker và binding trước khi nhập. Không tự nhập thư viện. Khi mất locator, yêu cầu hủy chờ Shell giữa các lượt I/O. Không đảm bảo ngắt được COM đang block. Trong lúc USB giữ lượt ghi theo hồ sơ, /begin LAN trả 409. Nếu lượt LAN còn ghi thì người dùng cần đợi rồi bắt đầu USB lại. Sau 30 giây không ghi, khi cấp lượt USB, vô hiệu lượt LAN cũ và giữ tệp staging.

Dùng lại Jobs và Compare theo lô 500, kiểm ID nguồn, tên, kích thước, thời gian sửa và dấu tệp đích. Thiếu thời gian sửa thì đọc và hash. Metadata trùng không chứng minh hash nguồn. Lần đầu đổi đường có thể đọc lại tệp để xác minh. 31/31 test Core đạt, PC và APK build thành công. Chưa cài APK mới, chưa thử thiết bị thật, chưa xác minh đổi đường tự động, tốc độ hoặc rút cáp. Không dùng kho thật. Mở Open-Verified-Demo.cmd sau khi đóng demo cũ.

### 12.11. Ảnh bìa và tiếp tục USB

Bản pc-covers dùng Shell thumbnail trên luồng STA sau khi kiểm liên kết, giữ ưu tiên ảnh Wi-Fi, thử tối đa 4 tệp mỗi album. Mã external_primary// chỉ tới thư mục gốc bộ nhớ trong. Xiaomi thực tế trả ảnh bìa 17/19 album. UI kho demo hiện Đã cắm USB, tạm dừng vẫn giữ 1/19 thư mục đã chọn, Tiếp tục mở xác nhận 136 tệp. Đã chọn Không, chưa chạy sao lưu hàng loạt. 32/32 test đồng bộ đạt.

### 12.12. Tiếp tục theo album

pc-albums chuyển tác vụ USB sang PhoneHost.Usb.cs. Tiếp tục trên thẻ và hàng đợi, Lưu và sao lưu khi không tạm dừng và Quét lại dùng lựa chọn đã lưu. Bỏ hộp xác nhận số tệp và cửa sổ tiến độ riêng. Vẫn kiểm binding trước khi đọc. Đã mở demo thấy Đã cắm USB, Quét lại, Lưu và sao lưu và 1/19 thư mục. Build PC và 32 kiểm thử Core đạt. Chưa chạy sao lưu cả album trên máy thật.

### 12.13. Bản pc-progress và APK tiến độ

Đã cài cập nhật và mở hai ứng dụng. Kho demo đang tạm dừng, 58 tệp, chọn Screenshots và Camera. PC hiển thị trạng thái cạnh tên và nút Tiếp tục sao lưu. Android hiển thị thẻ tiến độ USB qua phản hồi config khi có LAN. Thử nghiệm chỉ cáp cần cấp SAF đúng Download/LocalVault bằng Bật tiến độ USB rồi xác nhận mã PC lần đầu. Marker cho phép PC tạo tệp trạng thái ký, giới hạn 8, Android dọn biên nhận hợp lệ của khóa đã ghim. Cập nhật theo ranh giới tệp, có thể trễ khi tệp lớn. Chưa thử SAF, truyền tiến độ, thông báo hoặc xác nhận mã trực tiếp trên Xiaomi. Không coi build và việc cài app là nghiệm thu.

### 12.14. Đồng bộ lựa chọn album USB

Bản pc-sync và APK đã cập nhật trên Xiaomi. Android dựng ảnh bìa từ MediaStore bằng FolderCovers như Wi-Fi. PC trả lựa chọn bằng bit theo vị trí album trong catalog có mã riêng, revision, trạng thái tạm dừng, chỉ số album đang chạy và số lệnh đã nhận. Android chỉ áp dụng cấu hình đã xác thực của PC đã ghim đúng catalog. Khi Lưu, marker mang thay đổi có chữ ký, chỉ định khóa PC, số lệnh và revision gốc. Lệnh cũ không ghi đè lựa chọn mới hơn. Kiểm tra định kỳ khi cắm máy, lúc truyền kiểm tra ở ranh giới tệp. Dùng chung thẻ tiến độ, ảnh album và hiệu ứng sọc trên Android, tốc độ cập nhật qua cáp phụ thuộc MTP.

Đã kiểm tra trên Xiaomi trong kho demo tạm dừng. Lúc 21:21:03 nhận lệnh 1 từ điện thoại, số album tăng 2 lên 3 ở revision 39. Revision 40 trở về 2, PC gửi lại ack 1. 203 tệp không thay đổi. 33/33 kiểm thử Core đạt. Chưa kiểm thử thao tác giữa video lớn hoặc khi khóa màn hình.

### 12.15. Hàng đợi và phản hồi UI

Bản pc-queue và APK đã cài. USB chạy trên dispatcher STA riêng, hoãn tải lại toàn thư viện khi nhập. Hàng đợi tính % theo số tệp xử lý, byte và tốc độ theo lượt truyền. Android dùng thẻ gọn với vòng chấm xoay, mũi tên, số còn lại và ảnh đại diện album. 33/33 test đạt. Đã chạy thật khoảng 20 giây từ hàng đợi, tạm dừng lúc 21:27:52. 234 lên 243 media, thêm 9, 233 không đổi. UIA đọc 236/1552, 15,2%, còn 1316, 45,4 MB, 6,1 MB/s tại một thời điểm. Kiểm tra WM_NULL 143 mẫu tối đa 9 ms, không chứng minh tốc độ khung hình hay mọi tình huống. Chưa xem trực tiếp hoạt ảnh trên màn hình Android.
