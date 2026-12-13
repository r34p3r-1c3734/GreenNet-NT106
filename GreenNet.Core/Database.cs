using Microsoft.Data.SqlClient;

namespace GreenNet.Core;

public class Database
{
    private readonly string _cs;
    public Database(string connectionString) => _cs = connectionString;

    // Một số lỗi SQL Server là tạm thời (đặc biệt khi Always On chuyển primary sang replica).
    // Thử lại vài lần với khoảng chờ tăng dần để ứng dụng không chết ngay trong lúc failover.
    private static bool IsTransient(SqlException ex) => ex.Number is
        64 or 233 or 1205 or 4060 or 40197 or 40501 or 40613 or
        49918 or 49919 or 49920 or 10053 or 10054 or 10060 or 11001;

    private async Task<SqlConnection> OpenAsync()
    {
        const int attempts = 4;
        for (int i = 1; i <= attempts; i++)
        {
            var c = new SqlConnection(_cs);
            try
            {
                await c.OpenAsync();
                return c;
            }
            catch (SqlException ex) when (i < attempts && IsTransient(ex))
            {
                c.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(250 * i));
            }
            catch
            {
                c.Dispose();
                throw;
            }
        }
        throw new InvalidOperationException("Không mở được kết nối CSDL sau nhiều lần thử.");
    }

    public async Task PingAsync()
    {
        using var c = await OpenAsync();
        using var cmd = new SqlCommand("SELECT 1", c);
        await cmd.ExecuteScalarAsync();
    }

    public async Task<bool> CreateUserAsync(string user, string hash)
    {
        try
        {
            using var c = await OpenAsync();
            using var cmd = new SqlCommand(
                "IF NOT EXISTS (SELECT 1 FROM Users WHERE Username=@u) " +
                "BEGIN INSERT INTO Users(Username, PasswordHash) VALUES(@u, @h); SELECT 1; END ELSE SELECT 0;", c);
            cmd.Parameters.AddWithValue("@u", user);
            cmd.Parameters.AddWithValue("@h", hash);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }
        catch (SqlException ex) when (ex.Number == 2627 || ex.Number == 2601)
        {
            return false;   // trùng khóa do đăng ký đồng thời
        }
    }

    public async Task<string> GetPasswordHashAsync(string user)
    {
        using var c = await OpenAsync();
        using var cmd = new SqlCommand("SELECT PasswordHash FROM Users WHERE Username=@u", c);
        cmd.Parameters.AddWithValue("@u", user);
        return (await cmd.ExecuteScalarAsync()) as string;
    }

    public async Task<string> CreateTokenAsync(string user)
    {
        var token = Guid.NewGuid().ToString();
        using var c = await OpenAsync();
        using var cmd = new SqlCommand(
            "DELETE FROM Tokens WHERE ExpiresAt < SYSUTCDATETIME(); " +
            "INSERT INTO Tokens(Token, Username, ExpiresAt) VALUES(@t, @u, DATEADD(HOUR, 8, SYSUTCDATETIME()));", c);
        cmd.Parameters.AddWithValue("@t", token);
        cmd.Parameters.AddWithValue("@u", user);
        await cmd.ExecuteNonQueryAsync();
        return token;
    }

    public async Task<string> GetUserByTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length != 36) return null;
        using var c = await OpenAsync();
        using var cmd = new SqlCommand(
            "SELECT Username FROM Tokens WHERE Token=@t AND ExpiresAt > SYSUTCDATETIME()", c);
        cmd.Parameters.AddWithValue("@t", token);
        return (await cmd.ExecuteScalarAsync()) as string;
    }

    public async Task InsertSessionAsync(string user, SessionRow r)
    {
        using var c = await OpenAsync();
        using var cmd = new SqlCommand(
            "INSERT INTO Sessions(Username, ServerName, FileName, FileSizeBytes, BytesSent, Algo, Protocol, Encrypted, " +
            "DurationMs, RttMs, CpuMs, EnergyJ, GreenScore, Sha256Ok) " +
            "VALUES(@u,@sv,@fn,@fs,@bs,@al,@pr,@en,@du,@rt,@cp,@ej,@gs,@ok)", c);
        cmd.Parameters.AddWithValue("@u", user);
        cmd.Parameters.AddWithValue("@sv", r.ServerName ?? "");
        cmd.Parameters.AddWithValue("@fn", r.FileName ?? "");
        cmd.Parameters.AddWithValue("@fs", r.FileSizeBytes);
        cmd.Parameters.AddWithValue("@bs", r.BytesSent);
        cmd.Parameters.AddWithValue("@al", r.Algo ?? "None");
        cmd.Parameters.AddWithValue("@pr", r.Protocol ?? "TCP");
        cmd.Parameters.AddWithValue("@en", r.Encrypted);
        cmd.Parameters.AddWithValue("@du", r.DurationMs);
        cmd.Parameters.AddWithValue("@rt", r.RttMs);
        cmd.Parameters.AddWithValue("@cp", r.CpuMs);
        cmd.Parameters.AddWithValue("@ej", r.EnergyJ);
        cmd.Parameters.AddWithValue("@gs", r.GreenScore);
        cmd.Parameters.AddWithValue("@ok", r.Sha256Ok);
        await cmd.ExecuteNonQueryAsync();
    }

    // ---- Upload checkpoint: cho phép client nối lại và gửi tiếp từ offset đã nhận ----
    // Nếu CSDL cũ chưa chạy Migration_v3 thiếu bảng thì các hàm dưới trả về "không có checkpoint"
    // thay vì làm hỏng chức năng gửi file (mã lỗi 208 = invalid object name).

    public async Task<UploadCheckpoint> GetCheckpointAsync(string user, string fileHash)
    {
        try
        {
            using var c = await OpenAsync();
            using var cmd = new SqlCommand(
                "SELECT FileName, FileSize, BytesReceived FROM UploadCheckpoints WHERE Username=@u AND FileHash=@h", c);
            cmd.Parameters.AddWithValue("@u", user);
            cmd.Parameters.AddWithValue("@h", fileHash);
            using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return null;
            return new UploadCheckpoint
            {
                FileHash = fileHash,
                FileName = rd.GetString(0),
                FileSize = rd.GetInt64(1),
                BytesReceived = rd.GetInt64(2)
            };
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            return null;
        }
    }

    public async Task SaveCheckpointAsync(string user, string fileHash, string fileName,
                                          long fileSize, long bytesReceived, string serverName)
    {
        try
        {
            using var c = await OpenAsync();
            using var cmd = new SqlCommand(
                "MERGE UploadCheckpoints AS t " +
                "USING (SELECT @u AS Username, @h AS FileHash) AS s " +
                "ON t.Username=s.Username AND t.FileHash=s.FileHash " +
                "WHEN MATCHED THEN UPDATE SET FileName=@fn, FileSize=@fs, BytesReceived=@br, " +
                "ServerName=@sv, UpdatedAt=SYSUTCDATETIME() " +
                "WHEN NOT MATCHED THEN INSERT(Username,FileHash,FileName,FileSize,BytesReceived,ServerName,UpdatedAt) " +
                "VALUES(@u,@h,@fn,@fs,@br,@sv,SYSUTCDATETIME());", c);
            cmd.Parameters.AddWithValue("@u", user);
            cmd.Parameters.AddWithValue("@h", fileHash);
            cmd.Parameters.AddWithValue("@fn", fileName ?? "");
            cmd.Parameters.AddWithValue("@fs", fileSize);
            cmd.Parameters.AddWithValue("@br", bytesReceived);
            cmd.Parameters.AddWithValue("@sv", serverName ?? "");
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // CSDL cũ chưa có bảng UploadCheckpoints: bỏ qua, vẫn gửi lại từ đầu được.
        }
    }

    public async Task DeleteCheckpointAsync(string user, string fileHash)
    {
        try
        {
            using var c = await OpenAsync();
            using var cmd = new SqlCommand("DELETE FROM UploadCheckpoints WHERE Username=@u AND FileHash=@h", c);
            cmd.Parameters.AddWithValue("@u", user);
            cmd.Parameters.AddWithValue("@h", fileHash);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
        }
    }

    public async Task<List<SessionRow>> GetSessionsAsync(string user)
    {
        var list = new List<SessionRow>();
        using var c = await OpenAsync();
        using var cmd = new SqlCommand(
            "SELECT TOP 1000 Id, CreatedAt, ServerName, FileName, FileSizeBytes, BytesSent, Algo, Encrypted, " +
            "DurationMs, RttMs, CpuMs, EnergyJ, GreenScore, Sha256Ok, Protocol FROM Sessions WHERE Username=@u ORDER BY Id DESC", c);
        cmd.Parameters.AddWithValue("@u", user);
        using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
        {
            list.Add(new SessionRow
            {
                Id = rd.GetInt32(0),
                CreatedAt = DateTime.SpecifyKind(rd.GetDateTime(1), DateTimeKind.Utc),
                ServerName = rd.GetString(2),
                FileName = rd.GetString(3),
                FileSizeBytes = rd.GetInt64(4),
                BytesSent = rd.GetInt64(5),
                Algo = rd.GetString(6),
                Encrypted = rd.GetBoolean(7),
                DurationMs = rd.GetDouble(8),
                RttMs = rd.GetDouble(9),
                CpuMs = rd.GetDouble(10),
                EnergyJ = rd.GetDouble(11),
                GreenScore = rd.GetDouble(12),
                Sha256Ok = rd.GetBoolean(13),
                Protocol = rd.GetString(14)
            });
        }
        return list;
    }
}

/// <summary>Trạng thái nhận dở một file, lưu trong bảng UploadCheckpoints.</summary>
public class UploadCheckpoint
{
    public string FileHash { get; set; }
    public string FileName { get; set; }
    public long FileSize { get; set; }
    public long BytesReceived { get; set; }
}
