using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Data;

public sealed class SqliteConnectionFactory
{
    private readonly string _databasePath;
    private readonly object _walInitLock = new();
    private volatile bool _walInitialized;

    public SqliteConnectionFactory(string databasePath)
    {
        _databasePath = databasePath;
    }

    public SqliteConnection OpenConnection()
    {
        string? dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // QUAN TRỌNG: Không dùng SqliteCacheMode.Shared với WAL vì Shared Cache khóa đồng thời đọc/ghi (gây đơ UI khi đang import)!
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 15
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        // Chỉ set journal_mode=WAL 1 lần duy nhất (tránh xin khóa ghi độc quyền trên mỗi lần mở kết nối đọc!)
        if (!_walInitialized)
        {
            lock (_walInitLock)
            {
                if (!_walInitialized)
                {
                    using var walCmd = connection.CreateCommand();
                    walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                    walCmd.ExecuteNonQuery();
                    _walInitialized = true;
                }
            }
        }

        // Tối ưu đọc/ghi đồng thời không khóa UI trên HDD di động (WAL + synchronous=NORMAL an toàn tuyệt đối khi mất điện/crash app)
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 15000;
            PRAGMA temp_store = MEMORY;
            """;
        pragma.ExecuteNonQuery();

        return connection;
    }

    public void CheckpointAndFlush()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    public static void ClearAllPools()
    {
        SqliteConnection.ClearAllPools();
    }
}
