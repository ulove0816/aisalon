using System.Globalization;
using AISalon.Core.Events;
using AISalon.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AISalon.Tests;

/// <summary>为每个测试用例提供独立的临时数据库目录，测试结束后清理文件（释放文件锁后删除）。</summary>
public sealed class TestTempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "aisalon-tests", Guid.NewGuid().ToString("N"));

    public TestTempDir()
    {
        Directory.CreateDirectory(Path);
    }

    public string DbPath(string name = "test.db") => System.IO.Path.Combine(Path, name);

    public SalonStore CreateStore(SalonEventBus? bus = null, SalonSettings? settings = null, string? name = null)
        => new(DbPath(name ?? "test.db"), bus ?? new SalonEventBus(), settings);

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Windows 上杀软扫描或 SQLite 句柄延迟释放时允许下次清理，不影响测试结果。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static int ReadUserVersion(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public static long ScalarLong(string databasePath, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>在独立 STA 线程上运行需要 WPF Dispatcher 的代码。</summary>
    public static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            throw new AggregateException(captured);
        }
    }
}
