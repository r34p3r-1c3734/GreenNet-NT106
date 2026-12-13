# Cải tiến kiến trúc GreenNet: chịu tải, dự phòng và phục hồi phiên truyền

Tài liệu này giải thích phần cải tiến đi kèm sơ đồ
[`KienTruc_GreenNet.html`](KienTruc_GreenNet.html). Mục tiêu là **giữ nguyên công nghệ của đồ án**
(C# .NET 8 WinForms, TCP/UDP tự cài đặt, SQL Server) và chỉ thêm những gì có thể triển khai thật
trong phạm vi môn học:

| Vấn đề của bản cũ | Cải tiến trong bản này |
| --- | --- |
| Một Load Balancer duy nhất → LB chết là toàn hệ thống mất định tuyến | Chạy **2 LB active–active**, client cấu hình danh sách LB và tự chuyển khi LB đầu không trả lời |
| Server nhận kết nối vô hạn → dồn hàng đợi, cạn socket/RAM khi tải cao | **Giới hạn N kết nối xử lý đồng thời** bằng `SemaphoreSlim`, kết nối vượt ngưỡng bị đóng ngay |
| Mất kết nối giữa phiên = gửi lại từ đầu | **Upload checkpoint** trong SQL + file tạm `.part`: client gửi lại cùng `FileHash` sẽ được trả `ResumeOffset` và chỉ gửi phần còn thiếu |
| SQL Server là một điểm chết duy nhất | Hướng dẫn cấu hình **Always On Availability Group**; lớp `Database` có retry khi failover |
| Danh sách server của LB mất khi đóng ứng dụng | LB lưu danh sách vào `lb_nodes.json` để bản LB thứ hai dùng chung cấu hình |

---

## 1. Giới hạn đồng thời trên Server

`GreenNet.Server/ServerEngine.cs`

- Thuộc tính mới `MaxConcurrentClients` (mặc định **128**).
- Mỗi kết nối TCP được cấp một slot của `SemaphoreSlim`. Khi hết slot, server **đóng kết nối mới ngay**
  và ghi log `Từ chối kết nối mới: đã đạt giới hạn …` — đây là backpressure, không phải xếp hàng.
- Có thể đổi nhanh khi demo mà không sửa mã:

```powershell
$env:GREENNET_MAX_CLIENTS = "32"
.\GreenNet.Server.exe
```

Vì sao dùng `SemaphoreSlim` mà không dùng hàng đợi: hàng đợi chỉ làm chậm thời điểm sụp; từ chối sớm
giúp client biết ngay để thử server khác (LB có server B) thay vì treo.

## 2. Gửi tiếp file sau khi mất kết nối (resume)

### Phía server

1. Client gửi `SEND` kèm `FileHash` (SHA-256 hex của toàn file).
2. Server tra bảng `UploadCheckpoints` theo `(Username, FileHash)`.
   Nếu có checkpoint và file tạm `Received/<Server>/<userKey>_<hash>.part` còn đủ dữ liệu,
   server cắt file về đúng offset đã ghi rồi trả `ResumeOffset` trong `OK`.
3. Trong lúc nhận, cứ mỗi **~8 MB** server `Flush` rồi cập nhật `BytesReceived`.
4. Khi đủ byte, server **băm lại toàn file** và so với `FileHash`; chỉ khi khớp mới trả `DONE`.
5. Hoàn tất (hoặc dữ liệu hỏng) → xóa checkpoint và file tạm.
   Mất mạng / người dùng hủy → **giữ** file tạm + checkpoint để lần sau gửi tiếp.

### Phía client

`GreenNet.Client/FileSender.cs`

- Băm file trước khi gửi, gửi `FileHash` trong `SEND`.
- Đọc `ResumeOffset`, tua file tới offset đó; phần đã có vẫn được đọc để tính SHA-256 nhưng **không truyền lại**.
- Kết quả có thêm `ResumedFrom`; frmMain ghi log “Đã gửi tiếp từ byte …”.

### Vì sao kiểm tra SHA-256 toàn file vẫn đúng

Client băm cả file (kể cả phần đã gửi trước đó), server băm file tạm sau khi ghép đủ.
Hai bên độc lập nên nếu file nguồn bị sửa giữa hai lần gửi, hash lệch và phiên bị từ chối —
không thể “resume” một file đã thay đổi.

### Giới hạn cần biết

- Checkpoint gắn với **một server** (file `.part` nằm trên máy server đó). Nếu LB chọn server khác,
  lần gửi đó bắt đầu lại từ đầu. Muốn resume xuyên server cần kho lưu dùng chung (SMB/NAS) — ngoài phạm vi đồ án.
- File tạm có thể còn lại trong `Received/<Server>` nếu phiên bị bỏ dở; có thể xóa khi server đang dừng.
- Băm trước khi gửi đọc file thêm một lần: với file rất lớn, thời gian bắt đầu tăng tương ứng.

## 3. Hai Load Balancer active–active

LB vốn **không giữ trạng thái** (chỉ hỏi `STATUS` các server rồi trả địa chỉ), nên chạy hai bản là đủ:

1. Máy LB #1 và LB #2 cùng chạy cổng **9000**.
2. Trong frmLoadBalancer của LB #1 thêm server A/B; danh sách được lưu vào `lb_nodes.json`
   cạnh file chạy. Chép file này sang thư mục chạy của LB #2 để hai bên cùng danh sách.
3. Trên client, ô **Địa chỉ** nhận danh sách, ví dụ:

```
192.168.1.10, 192.168.1.11
```

hoặc ghi rõ cổng:

```
192.168.1.10:9000, 192.168.1.11:9001
```

4. Client thử LB theo thứ tự (bắt đầu từ LB đã dùng thành công gần nhất); LB nào trả lời trước thì dùng.
   Nếu server mà LB chỉ định vừa chết, client hỏi lại LB (tối đa 2 vòng) để lấy server khác.

Lưu ý: hai LB không cần đồng bộ thuật toán; mỗi bên có thể chọn Round-robin / Least-connections /
Energy-aware riêng. Vì không chia sẻ trạng thái, bộ đếm phân phối của mỗi LB là độc lập — chấp nhận được
với quy mô đồ án.

## 4. SQL Server Always On Availability Group

Không cần sửa schema: chỉ cần đưa database `GreenNet` vào một Availability Group (AG) và cho ứng dụng
kết nối qua **AG listener**.

Tóm tắt các bước (SQL Server Standard/Enterprise, 2 node):

1. Bật tính năng Always On và khởi động lại cả hai instance SQL Server.
2. Tạo endpoint mirroring trên mỗi node và cấp quyền; bật `AUTO_SEEDING` (SQL 2016+) để đơn giản hóa.
3. Tạo Availability Group với listener, ví dụ `GreenNetAG` cổng `1433`:

```sql
CREATE AVAILABILITY GROUP GreenNetAG
WITH (AUTOMATED_BACKUP_PREFERENCE = SECONDARY)
FOR DATABASE GreenNet
REPLICA ON
  N'SQL1' WITH (ENDPOINT_URL = N'TCP://sql1.corp.local:5022',
                FAILOVER_MODE = AUTOMATIC, AVAILABILITY_MODE = SYNCHRONOUS_COMMIT,
                SEEDING_MODE = AUTOMATIC),
  N'SQL2' WITH (ENDPOINT_URL = N'TCP://sql2.corp.local:5022',
                FAILOVER_MODE = AUTOMATIC, AVAILABILITY_MODE = SYNCHRONOUS_COMMIT,
                SEEDING_MODE = AUTOMATIC);
GO
ALTER AVAILABILITY GROUP GreenNetAG ADD LISTENER N'GreenNetAG'
  (WITH IP ((N'10.0.0.50', N'255.255.255.0')), PORT = 1433);
GO
```

4. Chuỗi kết nối trong frmServer trỏ tới listener, kèm các tùy chọn tăng khả năng chịu failover:

```
Server=tcp:GreenNetAG,1433;Database=GreenNet;User Id=...;Password=...;
Encrypt=True;TrustServerCertificate=True;
ConnectRetryCount=5;ConnectRetryInterval=3;MultiSubnetFailover=True;
```

`Database.OpenAsync` đã tự thử lại các mã lỗi tạm thời thường gặp khi AG chuyển primary
(4060, 40613, 40197, 1205, …) với khoảng chờ tăng dần.

5. Trong AG, mỗi server A/B dùng **cùng một chuỗi kết nối** — không cần biết node nào đang là primary.

Kiểm thử: chuyển primary thủ công (`ALTER AVAILABILITY GROUP GreenNetAG FAILOVER;`) trong lúc client
đang gửi file. Phiên đang dở sẽ đứt (đúng như mất kết nối); lần gửi lại sẽ resume từ checkpoint.

## 5. Thay đổi giao thức (tương thích ngược)

| Thông điệp | Trường thêm | Ý nghĩa |
| --- | --- | --- |
| `SEND` | `FileHash` | SHA-256 hex của toàn file; thiếu/không hợp lệ → server nhận như cũ, không resume |
| `OK` (trả lời `SEND`) | `ResumeOffset` | Số byte server đã có; client tua file tới offset này |

Client cũ gửi `SEND` không có `FileHash` vẫn hoạt động (nhận từ đầu, không lưu checkpoint).
Server cũ trả `OK` không có `ResumeOffset` (mặc định 0) nên client mới vẫn gửi từ đầu.

## 6. Cơ sở dữ liệu

Chạy `db/Migration_v3.sql` nếu database đã tạo từ trước:

```sql
USE GreenNet;
GO
IF OBJECT_ID('dbo.UploadCheckpoints','U') IS NULL
    CREATE TABLE UploadCheckpoints (...);
```

`db/Schema.sql` đã được cập nhật để database tạo mới có sẵn bảng này.

## 7. Kịch bản demo gợi ý

1. **Chịu tải:** đặt `GREENNET_MAX_CLIENTS=4`, mở 6 client cùng gửi; 2 client nhận thông báo bị từ chối,
   server ghi log giới hạn. LB vẫn trả server B nếu server A đầy (số client lấy từ `STATUS`).
2. **Phục hồi phiên:** gửi file vài trăm MB, giữa chừng tắt mạng (hoặc `Stop` server rồi `Start`),
   sau đó gửi lại đúng file đó. Log server ghi `gửi tiếp … từ offset …`; thời gian gửi lần hai ngắn hơn rõ rệt.
3. **LB dự phòng:** chạy 2 LB, nhập cả hai địa chỉ ở client; tắt LB #1, đăng nhập/gửi file vẫn tiếp tục qua LB #2.
4. **SQL failover:** chuyển primary của AG trong lúc đăng nhập; thao tác tiếp theo thành công sau vài giây retry.
