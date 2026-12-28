using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Data;

public sealed class SqliteConnectionFactory
{
    private const int BusyTimeoutMs = 60_000;
    private const int DefaultTimeoutSeconds = 60;
    private const int MaxBusyRetries = 6;
    private static readonly object ConfiguredSentinel = new();

    private readonly string _databasePath;
    private readonly object _walInitLock = new();
    private readonly object _writeLock = new();
    private readonly ConditionalWeakTable<object, object> _configuredHandles = new();
    private volatile bool _walInitialized;
    private long _writeVersion;

    /// <summary>
    /// v1.0.0: Tự động tăng sau mỗi thao tác ghi SQLite để UI Tab Cache biết chính xác dữ liệu có thay đổi hay chưa.
    /// </summary>
    public long WriteVersion => Volatile.Read(ref _writeVersion);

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
            DefaultTimeout = DefaultTimeoutSeconds
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        // Kết nối lấy lại từ pool giữ nguyên native handle (sqlite3*) và toàn bộ PRAGMA đã thiết lập -> tránh chạy lại 5 PRAGMA mỗi truy vấn!
        object? nativeHandle = connection.Handle;
        if (nativeHandle is not null && _configuredHandles.TryGetValue(nativeHandle, out _))
            return connection;

        // Đặt busy_timeout ĐẦU TIÊN trước mọi PRAGMA khác (kể cả journal_mode = WAL)
        using (var busyCmd = connection.CreateCommand())
        {
            busyCmd.CommandText = $"PRAGMA busy_timeout = {BusyTimeoutMs};";
            busyCmd.ExecuteNonQuery();
        }

        // Chỉ set journal_mode=WAL 1 lần duy nhất (tránh xin khóa ghi độc quyền trên mỗi lần mở kết nối đọc!)
        if (!_walInitialized)
        {
            lock (_walInitLock)
            {
                if (!_walInitialized)
                {
                    ExecuteWithBusyRetry(() =>
                    {
                        using var walCmd = connection.CreateCommand();
                        walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                        walCmd.ExecuteNonQuery();
                    });
                    _walInitialized = true;
                }
            }
        }

        // LV-001 / LV-013: An toàn tuyệt đối cho ổ USB HDD rời:
        // - synchronous = FULL chống mất commit khi mất điện / rút ổ đột ngột
        // - mmap_size = 0 tránh crash SEH EXCEPTION_IN_PAGE_ERROR khi rút cáp USB
        // - cache_size = 16 MB/kết nối tránh phình RAM trên connection pool
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA synchronous = FULL;
            PRAGMA foreign_keys = ON;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -16384;
            PRAGMA mmap_size = 0;
            """;
        pragma.ExecuteNonQuery();

        if (nativeHandle is not null)
            _configuredHandles.AddOrUpdate(nativeHandle, ConfiguredSentinel);

        return connection;
    }

    /// <summary>
    /// Tuần tự hóa mọi thao tác GHI trong tiến trình (SQLite WAL vốn chỉ cho phép 1 writer tại 1 thời điểm)
    /// kèm tự động thử lại khi gặp SQLITE_BUSY (5) / SQLITE_LOCKED (6).
    /// Các thao tác ĐỌC không đi qua khóa này nên UI vẫn đọc song song 100% không bị đơ.
    /// </summary>
    public void ExecuteWrite(Action<SqliteConnection> action)
    {
        ExecuteWrite<object?>(conn =>
        {
            action(conn);
            return null;
        });
    }

    public T ExecuteWrite<T>(Func<SqliteConnection, T> action)
    {
        lock (_writeLock)
        {
            return ExecuteWithBusyRetry(() =>
            {
                using var conn = OpenConnection();
                T result = action(conn);
                Interlocked.Increment(ref _writeVersion);
                return result;
            });
        }
    }

    /// <summary>
    /// Thực thi giao dịch ghi ở chế độ BEGIN IMMEDIATE (deferred: false) dưới khóa ghi tuần tự,
    /// triệt tiêu hoàn toàn deadlock nâng cấp khóa READ -> WRITE (vốn trả SQLite Error 5 ngay lập tức bất chấp busy_timeout).
    /// </summary>
    public void ExecuteWriteTransaction(Action<SqliteConnection, SqliteTransaction> action)
    {
        ExecuteWriteTransaction<object?>((conn, tx) =>
        {
            action(conn, tx);
            return null;
        });
    }

    public T ExecuteWriteTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        lock (_writeLock)
        {
            return ExecuteWithBusyRetry(() =>
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction(deferred: false);
                T result = action(conn, tx);
                tx.Commit();
                Interlocked.Increment(ref _writeVersion);
                return result;
            });
        }
    }

    public void CheckpointAndFlush(bool truncate = true)
    {
        ExecuteWrite(conn =>
        {
            using (var opt = conn.CreateCommand())
            {
                opt.CommandText = "PRAGMA optimize;";
                try { opt.ExecuteNonQuery(); } catch { }
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = truncate
                ? "PRAGMA wal_checkpoint(TRUNCATE);"
                : "PRAGMA wal_checkpoint(PASSIVE);";
            cmd.ExecuteNonQuery();
        });
    }

    public static bool IsBusyOrLocked(SqliteException ex) =>
        ex.SqliteErrorCode is 5 or 6; // SQLITE_BUSY (5), SQLITE_LOCKED (6)

    public static void ExecuteWithBusyRetry(Action action)
    {
        ExecuteWithBusyRetry<object?>(() =>
        {
            action();
            return null;
        });
    }

    public static T ExecuteWithBusyRetry<T>(Func<T> action)
    {
        int delayMs = 100;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (SqliteException ex) when (IsBusyOrLocked(ex) && attempt < MaxBusyRetries)
            {
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 2000);
            }
        }
    }

    public static void ClearAllPools()
    {
        SqliteConnection.ClearAllPools();
    }
}
