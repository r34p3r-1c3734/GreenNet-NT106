using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using GreenNet.Core;

namespace GreenNet.Server;

/// <summary>
/// Lõi server: mọi kết nối điều khiển đi qua TLS với chứng chỉ cố định (vân tay được client ghim).
/// File đi qua TCP (cùng kênh TLS) hoặc UDP tin cậy (cổng UDP trùng cổng TCP, dữ liệu mã hóa AES-GCM).
/// </summary>
public class ServerEngine
{
    private const long MaxFileSize = 2L * 1024 * 1024 * 1024;
    private const long CheckpointEveryBytes = 8L * 1024 * 1024;
    private static readonly Regex UserRx = new("^[A-Za-z0-9_]{3,30}$");

    private readonly Database _db;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, object> _partialLocks = new();
    private TcpListener _listener;
    private RudpHub _hub;
    private X509Certificate2 _cert;
    private Thread _thread;
    private CancellationTokenSource _cts;
    private SemaphoreSlim _slots;
    private int _clients;
    private double _energy;
    private double _score = 100;

    public string Name { get; }
    public int Port { get; }
    public string FingerprintText { get; private set; } = "";
    /// <summary>false (mặc định): nhận, kiểm tra SHA-256 rồi hủy ngay trong bộ nhớ, KHÔNG ghi file xuống đĩa.</summary>
    public bool SaveReceivedFiles { get; set; }
    /// <summary>
    /// Số kết nối điều khiển được xử lý đồng thời. Khi vượt ngưỡng, kết nối mới bị đóng ngay
    /// (backpressure) thay vì dồn hàng đợi làm cạn socket/RAM của server.
    /// </summary>
    public int MaxConcurrentClients { get; set; } = 128;
    public event Action<string> Log;

    public bool IsRunning => _listener != null;
    public int Clients => Volatile.Read(ref _clients);
    public double EnergyJ { get { lock (_lock) return _energy; } }
    public double Score { get { lock (_lock) return _score; } }

    public ServerEngine(string name, int port, string connectionString)
    {
        Name = name;
        Port = port;
        _db = new Database(connectionString);
        // Cho phép chỉnh giới hạn đồng thời khi demo tải cao: set GREENNET_MAX_CLIENTS=32
        if (int.TryParse(Environment.GetEnvironmentVariable("GREENNET_MAX_CLIENTS"), out int max) && max > 0)
            MaxConcurrentClients = max;
    }

    private void Write(string msg) => Log?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    public void Start()
    {
        if (IsRunning) return;
        _cert = ServerIdentity.LoadOrCreate(Name);
        FingerprintText = Fingerprint.Of(_cert);
        _hub = new RudpHub(Port);
        TcpListener l;
        try
        {
            l = new TcpListener(IPAddress.Any, Port);
            l.Start();
        }
        catch
        {
            _hub.Dispose();
            _hub = null;
            throw;
        }
        if (MaxConcurrentClients < 1) MaxConcurrentClients = 1;
        _slots = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        _cts = new CancellationTokenSource();
        _listener = l;
        var ct = _cts.Token;
        _thread = new Thread(() => AcceptLoop(l, ct)) { IsBackground = true, Name = "Accept-" + Name };
        _thread.Start();
        Write($"Server '{Name}' lắng nghe TCP+UDP ở cổng {Port}.");
        Write($"Giới hạn {MaxConcurrentClients} kết nối đồng thời (kết nối vượt ngưỡng bị từ chối ngay).");
        Write($"Vân tay khóa SHA-256: {FingerprintText}");
    }

    public void Stop()
    {
        if (_listener == null) return;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _listener = null;
        _hub?.Dispose();
        _hub = null;
        _cert?.Dispose();
        _cert = null;
        var slots = _slots;
        _slots = null;
        slots?.Dispose();
        Write("Đã dừng server.");
    }

    private void AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
            c.NoDelay = true;

            var slots = _slots;
            if (slots == null) { c.Dispose(); break; }
            if (!slots.Wait(0))
            {
                Write($"Từ chối kết nối mới: đã đạt giới hạn {MaxConcurrentClients} kết nối đồng thời.");
                try { c.Client.Shutdown(SocketShutdown.Both); } catch { }
                c.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(c, ct); }
                finally
                {
                    // Stop() có thể dispose semaphore trong lúc tác vụ còn chạy.
                    try { slots.Release(); } catch (ObjectDisposedException) { }
                }
            });
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        Interlocked.Increment(ref _clients);
        var remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        try
        {
            using var client = tcp;
            var cert = _cert;
            if (cert == null) return;
            using var ns = await SecureChannel.ServerAsync(client.GetStream(), cert, ct);

            while (!ct.IsCancellationRequested)
            {
                Msg m;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(TimeSpan.FromMinutes(5));
                    m = await Framing.ReadJsonAsync<Msg>(ns, idle.Token);
                }

                switch (m.Type)
                {
                    case "PING":
                        await Framing.WriteJsonAsync(ns, new Msg { Type = "PONG" }, ct);
                        break;
                    case "STATUS":
                        await Framing.WriteJsonAsync(ns, new Msg { Type = "OK", Clients = Clients, EnergyJ = EnergyJ, Score = Score }, ct);
                        break;
                    case "REGISTER":
                        await Framing.WriteJsonAsync(ns, await RegisterAsync(remote, m), ct);
                        break;
                    case "LOGIN":
                        await Framing.WriteJsonAsync(ns, await LoginAsync(remote, m), ct);
                        break;
                    case "HISTORY":
                        await Framing.WriteJsonAsync(ns, await HistoryAsync(m), ct);
                        break;
                    case "REPORT":
                        await Framing.WriteJsonAsync(ns, await ReportAsync(m), ct);
                        break;
                    case "SEND":
                        await ReceiveFileAsync(ns, m, ct);
                        break;
                    default:
                        await Framing.WriteJsonAsync(ns, Err("Yêu cầu không hợp lệ."), ct);
                        break;
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            Write($"[{remote}] Bắt tay TLS thất bại: {ex.Message}");
        }
        catch (Exception ex)
        {
            Write($"[{remote}] Lỗi: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _clients);
        }
    }

    private static Msg Err(string text) => new() { Type = "ERR", Text = text };

    private async Task<Msg> RegisterAsync(string remote, Msg m)
    {
        var user = (m.User ?? "").Trim();
        var pass = m.Pass ?? "";
        if (!UserRx.IsMatch(user)) return Err("Tên đăng nhập phải có 3–30 ký tự: chữ, số hoặc dấu _.");
        if (pass.Length < 6 || pass.Length > 40) return Err("Mật khẩu phải có từ 6 đến 40 ký tự.");
        try
        {
            bool created = await _db.CreateUserAsync(user, CryptoHelper.HashPassword(pass));
            if (!created) return Err("Tên đăng nhập đã tồn tại.");
            Write($"[{remote}] Đăng ký tài khoản '{user}'.");
            return new Msg { Type = "OK" };
        }
        catch (Exception ex)
        {
            Write($"Lỗi CSDL (đăng ký): {ex.Message}");
            return Err("Lỗi hệ thống, vui lòng thử lại sau.");
        }
    }

    private async Task<Msg> LoginAsync(string remote, Msg m)
    {
        var user = (m.User ?? "").Trim();
        var pass = m.Pass ?? "";
        if (user.Length == 0 || pass.Length == 0 || pass.Length > 40) return Err("Thiếu thông tin đăng nhập.");
        try
        {
            var hash = await _db.GetPasswordHashAsync(user);
            if (hash == null || !CryptoHelper.VerifyPassword(pass, hash))
            {
                await Task.Delay(500);   // làm chậm dò mật khẩu
                Write($"[{remote}] Đăng nhập thất bại: '{user}'.");
                return Err("Sai tên đăng nhập hoặc mật khẩu.");
            }
            var token = await _db.CreateTokenAsync(user);
            Write($"[{remote}] '{user}' đăng nhập.");
            return new Msg { Type = "OK", Token = token };
        }
        catch (Exception ex)
        {
            Write($"Lỗi CSDL (đăng nhập): {ex.Message}");
            return Err("Lỗi hệ thống, vui lòng thử lại sau.");
        }
    }

    private async Task<Msg> HistoryAsync(Msg m)
    {
        try
        {
            var user = await _db.GetUserByTokenAsync(m.Token);
            if (user == null) return Err("Phiên đăng nhập không hợp lệ hoặc đã hết hạn.");
            return new Msg { Type = "OK", Rows = await _db.GetSessionsAsync(user) };
        }
        catch (Exception ex)
        {
            Write($"Lỗi CSDL (lịch sử): {ex.Message}");
            return Err("Lỗi hệ thống, vui lòng thử lại sau.");
        }
    }

    private static double Clean(double v) => double.IsFinite(v) && v >= 0 ? v : 0;

    private async Task<Msg> ReportAsync(Msg m)
    {
        try
        {
            var user = await _db.GetUserByTokenAsync(m.Token);
            if (user == null) return Err("Phiên đăng nhập không hợp lệ hoặc đã hết hạn.");

            var name = Path.GetFileName(m.FileName ?? "");
            if (name.Length > 260) name = name[..260];
            string algo = m.Algo == "Auto" ? "Auto"
                : Enum.TryParse<CompressAlgo>(m.Algo, out var a) ? a.ToString() : "None";

            var row = new SessionRow
            {
                ServerName = Name,
                FileName = name,
                FileSizeBytes = Math.Max(0, m.FileSize),
                BytesSent = Math.Max(0, m.BytesSent),
                Algo = algo,
                Protocol = m.Protocol == "UDP" ? "UDP" : "TCP",
                Encrypted = m.Encrypted,
                DurationMs = Clean(m.DurationMs),
                RttMs = Clean(m.RttMs),
                CpuMs = Clean(m.CpuMs),
                EnergyJ = Clean(m.EnergyJ),
                GreenScore = Math.Min(Clean(m.Score), 100),
                Sha256Ok = m.Ok
            };
            await _db.InsertSessionAsync(user, row);

            lock (_lock)
            {
                _energy += row.EnergyJ;
                _score = 0.7 * _score + 0.3 * row.GreenScore;
            }
            Write($"Phiên của '{user}': {name} ({row.Protocol}, {row.Algo}), {row.EnergyJ:0.000} J, Green Score {row.GreenScore:0.0}.");
            return new Msg { Type = "OK" };
        }
        catch (Exception ex)
        {
            Write($"Lỗi CSDL (báo cáo): {ex.Message}");
            return Err("Lỗi hệ thống, vui lòng thử lại sau.");
        }
    }

    private async Task ReceiveFileAsync(Stream ns, Msg m, CancellationToken ct)
    {
        string user;
        try { user = await _db.GetUserByTokenAsync(m.Token); }
        catch (Exception ex)
        {
            Write($"Lỗi CSDL (xác thực): {ex.Message}");
            await Framing.WriteJsonAsync(ns, Err("Lỗi hệ thống, vui lòng thử lại sau."), ct);
            return;
        }
        if (user == null)
        {
            await Framing.WriteJsonAsync(ns, Err("Phiên đăng nhập không hợp lệ hoặc đã hết hạn."), ct);
            return;
        }
        if (m.FileSize <= 0 || m.FileSize > MaxFileSize)
        {
            await Framing.WriteJsonAsync(ns, Err("Kích thước file không hợp lệ."), ct);
            return;
        }

        bool udp = m.Protocol == "UDP";
        byte[] key = null;
        if (m.Encrypted)
        {
            try { key = Convert.FromBase64String(m.SessionKey ?? ""); }
            catch (FormatException) { key = null; }
            if (key == null || key.Length != 32)
            {
                await Framing.WriteJsonAsync(ns, Err("Khóa phiên AES không hợp lệ."), ct);
                return;
            }
        }
        if (udp && key == null)
        {
            await Framing.WriteJsonAsync(ns, Err("UDP yêu cầu bật mã hóa AES-256-GCM."), ct);
            return;
        }

        bool save = SaveReceivedFiles;
        var safeName = string.Concat((Path.GetFileName(m.FileName) ?? "file")
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (safeName.Length == 0) safeName = "file";

        var dir = Path.Combine(AppContext.BaseDirectory, "Received", Name);
        Directory.CreateDirectory(dir);

        string fileHash = NormalizeFileHash(m.FileHash);
        string userKey = ShortHash(user);
        // File tạm đặt theo (người dùng, hash file); khi SaveReceivedFiles = true sẽ được
        // đổi tên thành file cuối cùng, ngược lại bị xóa sau khi kiểm tra SHA-256.
        string partialPath = fileHash != null
            ? Path.Combine(dir, $"{userKey}_{fileHash}.part")
            : Path.Combine(dir, $"{userKey}_{Guid.NewGuid():N}.part");

        // Một file chỉ có một phiên nhận tại một thời điểm để tránh hai kết nối cùng ghi đè.
        // Bản thân mục trong từ điển là "khóa": thêm được = giữ khóa, xóa đi = nhả khóa.
        var gate = new object();
        if (!_partialLocks.TryAdd(partialPath, gate))
        {
            await Framing.WriteJsonAsync(ns, Err("File này đang được nhận ở một phiên khác."), ct);
            return;
        }

        // nguồn dữ liệu: cùng kênh TLS (TCP) hoặc luồng UDP tin cậy
        Stream source = ns;
        RudpHub hub = _hub;
        ulong sid = 0;
        RudpReceiver rcv = null;
        bool complete = false;
        bool corrupt = false;
        long total = 0;
        string hash = null;
        try
        {
            long resumeOffset = 0;
            if (fileHash != null)
            {
                try
                {
                    var cp = await _db.GetCheckpointAsync(user, fileHash);
                    if (cp != null && cp.FileSize == m.FileSize && File.Exists(partialPath))
                    {
                        long len = new FileInfo(partialPath).Length;
                        // Dữ liệu trên đĩa có thể nhiều hơn mốc checkpoint đã ghi (lần ghi cuối bị dở).
                        // Chỉ tin phần đã flush tới checkpoint và cắt bỏ phần dư để gửi tiếp an toàn.
                        if (cp.BytesReceived > 0 && cp.BytesReceived <= m.FileSize && len >= cp.BytesReceived)
                        {
                            using (var t = new FileStream(partialPath, FileMode.Open, FileAccess.Write, FileShare.None))
                                t.SetLength(cp.BytesReceived);
                            resumeOffset = cp.BytesReceived;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Write($"Không đọc được checkpoint của '{user}': {ex.Message}");
                }
                if (resumeOffset == 0)
                {
                    try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { }
                    try { await _db.DeleteCheckpointAsync(user, fileHash); } catch { }
                }
            }

            if (udp)
            {
                if (hub == null)
                {
                    await Framing.WriteJsonAsync(ns, Err("Server chưa mở UDP."), ct);
                    return;
                }
                sid = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
                rcv = hub.Register(sid);
                source = rcv;
            }

            total = resumeOffset;
            long nextCheckpoint = resumeOffset + CheckpointEveryBytes;
            if (resumeOffset > 0) Write($"'{user}' gửi tiếp '{safeName}' từ offset {resumeOffset:N0}.");

            await Framing.WriteJsonAsync(ns, new Msg
            {
                Type = "OK",
                UdpPort = Port,
                SessionId = sid,
                ResumeOffset = resumeOffset
            }, ct);

            using (var fs = new FileStream(partialPath,
                resumeOffset > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.Read, 81920, true))
            {
                while (true)
                {
                    byte[] frame;
                    using (var fcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        fcts.CancelAfter(TimeSpan.FromSeconds(60));
                        frame = await Framing.ReadAsync(source, fcts.Token);
                    }
                    if (frame.Length == 0) break;
                    if (key != null) frame = CryptoHelper.AesDecrypt(key, frame);
                    if (frame.Length < 1 || !Enum.IsDefined(typeof(CompressAlgo), (int)frame[0]))
                        throw new InvalidDataException("Chunk có mã thuật toán nén không hợp lệ.");
                    var algo = (CompressAlgo)frame[0];
                    var raw = CompressionHelper.Decompress(algo, frame.AsSpan(1).ToArray());
                    total += raw.Length;
                    if (total > m.FileSize) throw new InvalidDataException("Dữ liệu vượt kích thước đã khai báo.");
                    await fs.WriteAsync(raw, ct);

                    if (fileHash != null && total >= nextCheckpoint)
                    {
                        await fs.FlushAsync(ct);
                        await _db.SaveCheckpointAsync(user, fileHash, safeName, m.FileSize, total, Name);
                        nextCheckpoint = total + CheckpointEveryBytes;
                    }
                }
                await fs.FlushAsync(ct);
            }

            if (total != m.FileSize) throw new InvalidDataException("Dữ liệu nhận được thiếu so với khai báo.");
            hash = await CryptoHelper.Sha256FileAsync(partialPath, ct);
            if (fileHash != null && !string.Equals(hash, fileHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 toàn file không khớp với hash client khai báo.");
            complete = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or FormatException)
        {
            corrupt = true;
            Write($"Từ chối file của '{user}': {ex.Message}");
            try { await Framing.WriteJsonAsync(ns, Err(ex.Message), ct); } catch { }
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Quá 60 giây không nhận được chunk nào (client treo/mất mạng): báo rõ cho client
            // thay vì đóng im lặng, và giữ file tạm để lần sau gửi tiếp.
            Write($"'{user}' quá thời gian chờ khi gửi '{safeName}' – giữ phần đã nhận.");
            try { await Framing.WriteJsonAsync(ns, Err("Hết thời gian chờ dữ liệu (60 giây). Hãy gửi lại để tiếp tục từ chỗ dở."), ct); } catch { }
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not IOException)
        {
            // Lỗi phía server (ghi đĩa, CSDL…) hoặc lỗi không lường trước. Phải gửi ERR trước khi
            // đóng kết nối; nếu không client chỉ thấy "Unable to read beyond the end of the stream".
            Write($"Lỗi khi nhận '{safeName}' từ '{user}': {ex.Message}");
            try { await Framing.WriteJsonAsync(ns, Err("Lỗi phía server khi nhận file: " + ex.Message), ct); } catch { }
            throw;
        }
        finally
        {
            if (!complete)
            {
                long kept = 0;
                try { if (File.Exists(partialPath)) kept = new FileInfo(partialPath).Length; } catch { }

                if (corrupt || fileHash == null)
                {
                    try { File.Delete(partialPath); } catch { }
                    if (fileHash != null)
                    {
                        try { await _db.DeleteCheckpointAsync(user, fileHash); } catch { }
                    }
                }
                else if (fileHash != null && kept > 0)
                {
                    // Mất kết nối / người dùng hủy: giữ phần đã nhận để lần sau gửi tiếp (RESUME).
                    try { await _db.SaveCheckpointAsync(user, fileHash, safeName, m.FileSize, kept, Name); } catch { }
                }
            }

            if (rcv != null)
            {
                // giữ phiên UDP thêm một lúc để còn xác nhận (ACK) gói FIN bị gửi lại
                var h = hub; var id = sid;
                _ = Task.Delay(TimeSpan.FromSeconds(15)).ContinueWith(_ => h.Unregister(id));
            }

            _partialLocks.TryRemove(partialPath, out _);
        }

        // Chỉ chạm vào file sau khi đã đóng luồng ghi.
        if (complete)
        {
            try
            {
                if (save)
                {
                    var finalPath = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{safeName}");
                    File.Move(partialPath, finalPath);
                    Write($"Đã lưu '{safeName}' tại {finalPath}.");
                }
                else
                {
                    File.Delete(partialPath);
                }
                if (fileHash != null) await _db.DeleteCheckpointAsync(user, fileHash);
            }
            catch (Exception ex)
            {
                Write($"Không hoàn tất được file '{safeName}': {ex.Message}");
            }
        }

        Write($"Nhận xong '{safeName}' ({total:N0} byte, {(udp ? "UDP" : "TCP")}) từ '{user}'{(save ? "" : " – không lưu, đã hủy")}.");
        await Framing.WriteJsonAsync(ns, new Msg { Type = "DONE", Sha256 = hash, BytesSent = total }, ct);
    }

    /// <summary>Chỉ chấp nhận hash SHA-256 dạng hex 64 ký tự; giá trị lạ bị coi như không có resume.</summary>
    private static string NormalizeFileHash(string value)
    {
        if (value == null || value.Length != 64) return null;
        foreach (char c in value)
            if (!Uri.IsHexDigit(c)) return null;
        return value.ToUpperInvariant();
    }

    private static string ShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }
}