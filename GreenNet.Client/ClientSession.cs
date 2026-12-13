using System.Net.Sockets;
using GreenNet.Core;

namespace GreenNet.Client;

// Kết nối TLS tới server do Load Balancer chọn.
public sealed class ServerLink : IDisposable
{
    public TcpClient Tcp;
    public Stream Stream;      // SslStream đã xác thực khóa server
    public Msg Info;           // phản hồi của Load Balancer (Host, Port, Text = tên server)

    public void Dispose()
    {
        Stream?.Dispose();
        Tcp?.Dispose();
    }
}

// Trạng thái phiên và các hàm gọi Load Balancer / Server dùng chung cho các Form.
public static class ClientSession
{
    public static string LbHost = "127.0.0.1";
    public static int LbPort = 9000;
    public static string Username;
    public static string Token;
    public static SynchronizationContext UiContext;

    // Có thể cấu hình nhiều Load Balancer (active/active). Khi một LB chết, client tự thử LB kế tiếp.
    private static readonly List<(string Host, int Port)> LbEndpoints = new();
    private static int _lbIndex;

    /// <summary>
    /// Nhận danh sách "host:port, host2:port2" (dấu phẩy hoặc chấm phẩy).
    /// Mục không ghi cổng sẽ dùng <paramref name="fallbackPort"/>.
    /// Trả về null nếu hợp lệ, ngược lại là thông báo lỗi.
    /// </summary>
    public static string SetLbEndpoints(string spec, int fallbackPort)
    {
        var list = new List<(string Host, int Port)>();
        foreach (var raw in (spec ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var part = raw.Trim();
            if (part.Length == 0) continue;

            string host = part;
            int port = fallbackPort;
            int colon = part.LastIndexOf(':');
            if (colon > 0 && NetUtil.TryParsePort(part[(colon + 1)..], out int explicitPort))
            {
                host = part[..colon].Trim();
                port = explicitPort;
            }

            if (!NetUtil.IsValidHost(host)) return $"Địa chỉ Load Balancer không hợp lệ: {host}";
            if (port < 1 || port > 65535) return $"Cổng Load Balancer không hợp lệ: {port}";
            list.Add((host, port));
        }

        if (list.Count == 0) return "Chưa nhập địa chỉ Load Balancer.";
        lock (LbEndpoints)
        {
            LbEndpoints.Clear();
            LbEndpoints.AddRange(list);
            _lbIndex = 0;
        }
        LbHost = list[0].Host;
        LbPort = list[0].Port;
        return null;
    }

    private static (string Host, int Port)[] SnapshotLbEndpoints()
    {
        lock (LbEndpoints)
        {
            if (LbEndpoints.Count == 0) LbEndpoints.Add((LbHost, LbPort));
            return LbEndpoints.ToArray();
        }
    }

    private static int CurrentLbIndex(int count)
    {
        lock (LbEndpoints)
        {
            if (_lbIndex < 0 || _lbIndex >= count) _lbIndex = 0;
            return _lbIndex;
        }
    }

    // Hỏi người dùng có tin cậy khóa của server lần đầu không (chạy trên luồng giao diện).
    public static bool ConfirmNewServer(string endpoint, string fingerprint)
    {
        bool ok = false;
        void Ask()
        {
            var text =
                $"Đây là lần đầu bạn kết nối tới {endpoint}.\n\n" +
                $"Vân tay khóa (SHA-256):\n{fingerprint}\n\n" +
                "Hãy so sánh với vân tay hiển thị trên màn hình frmServer của server đó.\n" +
                "Chỉ chọn Yes nếu hai chuỗi TRÙNG KHỚP hoàn toàn. Nếu không chắc, chọn No.";
            ok = MessageBox.Show(Form.ActiveForm, text, "Xác thực server lần đầu",
                     MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        if (UiContext != null) UiContext.Send(_ => Ask(), null);
        else Ask();
        return ok;
    }

    //Hỏi Load Balancer nên kết nối server nào. Kênh này không bí mật; khóa server được xác thực ở bước TLS.
    //Nếu LB đang đứng đầu danh sách không trả lời, tự thử LB kế tiếp (active-active thủ công).
    public static async Task<Msg> AskLoadBalancerAsync(CancellationToken ct = default)
    {
        var endpoints = SnapshotLbEndpoints();
        int start = CurrentLbIndex(endpoints.Length);
        Exception last = null;

        for (int i = 0; i < endpoints.Length; i++)
        {
            int idx = (start + i) % endpoints.Length;
            var (host, port) = endpoints[idx];
            try
            {
                using var c = await NetUtil.ConnectAsync(host, port, 3000, ct);
                var ns = c.GetStream();
                await Framing.WriteJsonAsync(ns, new Msg { Type = "GETSERVER" }, ct);
                var r = await Framing.ReadJsonAsync<Msg>(ns, ct);
                if (r.Type != "OK")
                    throw new InvalidOperationException(r.Text ?? "Load Balancer không có server khả dụng.");

                lock (LbEndpoints) { _lbIndex = idx; }
                if (idx != start) LbHost = host;
                if (idx != start) LbPort = port;
                return r;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw new InvalidOperationException(
            $"Không kết nối được Load Balancer nào ({endpoints.Length} địa chỉ đã cấu hình). " +
            (last?.Message ?? ""), last);
    }

    public static async Task<ServerLink> ConnectToServerAsync(CancellationToken ct = default)
    {
        // Nếu server vừa chết, hỏi lại LB (LB sẽ trả server khác nếu có) thay vì bỏ cuộc ngay.
        const int attempts = 2;
        Exception last = null;

        for (int i = 0; i < attempts; i++)
        {
            var srv = await AskLoadBalancerAsync(ct);
            TcpClient tcp = null;
            try
            {
                tcp = await NetUtil.ConnectAsync(srv.Host, srv.Port, 3000, ct);
                var ssl = await SecureChannel.ClientAsync(tcp.GetStream(), srv.Host, srv.Port, ct);
                return new ServerLink { Tcp = tcp, Stream = ssl, Info = srv };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                tcp?.Dispose();
                last = ex;
            }
        }

        throw new InvalidOperationException("Không kết nối được server sau khi thử lại. " + (last?.Message ?? ""), last);
    }

    // Gửi một yêu cầu đơn tới server (qua TLS đã ghim khóa) và đọc phản hồi.
    public static async Task<Msg> RequestAsync(Msg m, CancellationToken ct = default)
    {
        using var link = await ConnectToServerAsync(ct);
        await Framing.WriteJsonAsync(link.Stream, m, ct);
        return await Framing.ReadJsonAsync<Msg>(link.Stream, ct);
    }
}
