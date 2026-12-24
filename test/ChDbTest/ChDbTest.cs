using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ChDb;

[TestClass]
public class ChDbTest
{
    [TestMethod]
    public void QueryVersionTest()
    {
        var result = ChDb.Query("select version()");
        Assert.IsNotNull(result);
        Assert.AreEqual(1UL, result.RowsRead);
        Assert.AreNotEqual(0UL, result.BytesRead);
        StringAssert.Matches(result.Text, new Regex(@"^\d+\.\d+\.\d+\.\d+\n$"));
        Assert.IsNull(result.ErrorMessage);
        Assert.AreNotEqual(TimeSpan.Zero, result.Elapsed);
    }

    [TestMethod]
    public void ChdbVersionTest()
    {
        // the tests run on the libchdb Directory.Build.props pins, unless the run names another, and not on one
        // that the library path happens to have
        var expected = Environment.GetEnvironmentVariable("CHDB_TEST_ENGINE_VERSION")
            ?? typeof(ChDbTest).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "ChdbVersion").Value;
        Assert.AreEqual(expected, Marshal.PtrToStringUTF8(NativeMethods.chdb_version()));
    }

    [TestMethod]
    public void QueryErrorTest()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => ChDb.Query(null!));
        // TODO behavior changed in 1.2.1
        var r1 = ChDb.Query("wrong_query");
        Assert.IsNotNull(r1);
        Assert.IsNull(r1.Text);
        Assert.IsNotNull(r1.ErrorMessage);

        var r2 = ChDb.Query("wrong_query", "PrettyCompact");
        Assert.IsNotNull(r2);
        Assert.IsNull(r2.Text);
        Assert.IsNotNull(r2.ErrorMessage);

        var r3 = ChDb.Query("select version()", "wrong_format");
        Assert.IsNotNull(r3);
        Assert.IsNull(r3.Text);
        StringAssert.Contains(r3.ErrorMessage, "Unknown format");
    }

    [TestMethod]
    public void NoDataTest()
    {
        // the engine state is process-wide since chdb v3, so clean up before and after
        ChDb.Query("drop table if exists x");
        var result = ChDb.Query("create table x(a UInt8, b UInt8, c UInt8) Engine=Memory");
        Assert.IsNotNull(result);
        Assert.AreEqual(0UL, result.RowsRead);
        Assert.AreEqual(0UL, result.BytesRead);
        Assert.IsNull(result.Text);
        Assert.IsNull(result.ErrorMessage);
        Assert.AreNotEqual(TimeSpan.Zero, result.Elapsed);
        Assert.IsTrue(0.1 > result.Elapsed.TotalSeconds);
        ChDb.Query("drop table if exists x");
    }

    [TestMethod]
    public void EmptyResultTest()
    {
        // filter to stay independent from tables created by other tests
        var sql = "show tables like 'no_such_table_%'";
        // the first access to the system tables in a process sets them up (25-200 ms on the
        // macOS runners), which is not what the elapsed time below is about
        ChDb.Query(sql);
        var result = ChDb.Query(sql);
        Assert.IsNotNull(result);
        Assert.AreEqual(0UL, result.RowsRead);
        Assert.AreEqual(0UL, result.BytesRead);
        Assert.AreEqual("", result.Text);
        Assert.IsNull(result.ErrorMessage);
        Assert.AreNotEqual(TimeSpan.Zero, result.Elapsed);
        Assert.IsTrue(0.1 > result.Elapsed.TotalSeconds);
    }

    [TestMethod]
    public void RowNumberTest()
    {
        var result = ChDb.Query("SELECT * FROM numbers(10)");
        Assert.IsNotNull(result);
        Assert.AreEqual(10UL, result.RowsRead);
    }

    [TestMethod]
    public void FormatTest()
    {
        Assert.AreEqual("1\t2\t3\n", ChDb.Query("SELECT 1 as a, 2 b, 3 c")!.Text);
        Assert.AreEqual("1,2,3\n", ChDb.Query("SELECT 1 as a, 2 b, 3 c", "CSV")!.Text);
        Assert.AreEqual("\"a\",\"b\",\"c\"\n1,2,3\n", ChDb.Query("SELECT 1 as a, 2 b, 3 c", "CSVWithNames")!.Text);
        StringAssert.Contains(ChDb.Query("SELECT 1 as a, 2 b, 3 c", "CSVWithNamesAndTypes")!.Text, "UInt8");
    }

    [TestMethod]
    public void InMemoryTest()
    {
        var sql =
            """
            create table test (a UInt8, b UInt8, c UInt8) Engine=Memory;
            insert into test values (1, 2, 3);
            select * from test; show tables like 'test';
            drop table test;show tables like 'test'
            """;
        var result = ChDb.Query(sql);
        Assert.IsNotNull(result);
        // since chdb v3 multi-statement queries return the output of all statements
        Assert.AreEqual("1\t2\t3\ntest\n", result.Text);
        Assert.AreEqual(null, result.ErrorMessage);
    }

    [TestMethod]
    public void S3ParquetTest()
    {
        var result = ChDb.Query("DESCRIBE s3('https://datasets-documentation.s3.eu-west-3.amazonaws.com/house_parquet/house_0.parquet')");
        Assert.IsNotNull(result);
        Assert.IsNull(result.ErrorMessage);
        StringAssert.StartsWith(result.Text, "price\tInt64");
    }

    [TestMethod]
    public void S3CountTest()
    {
        var result = ChDb.Query(
            """
            SELECT count()
            FROM s3('https://datasets-documentation.s3.eu-west-3.amazonaws.com/house_parquet/house_0.parquet')
            """);
        Assert.IsNotNull(result);
        Assert.IsNull(result.ErrorMessage);
        Assert.IsTrue(int.TryParse(result.Text, out var count));
        Assert.AreEqual(2772030, count);
    }

    [TestMethod]
    public void CsvTest()
    {
        var csv = """
            Name, Age, City
            John, 25, New York
            Alice, 30, London
            Bob, 22, Tokyo
            Eva, 28, Paris
            """;
        var dataPath = Path.Combine(Path.GetTempPath(), "chdb_dätä_数据");
        if (Directory.Exists(dataPath))
            Directory.Delete(dataPath, true);
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(".", "test.csv"), csv);
        using var session = new Session
        {
            IsTemp = false,
            Format = "PrettyCompact",
            DataPath = dataPath,
            LogLevel = "trace",
        };
        var result = session.Query("SELECT * FROM 'test.csv'", "CSVWithNamesAndTypes");
        // Console.WriteLine($"Error message:\n{result?.ErrorMessage}");
        // Console.WriteLine($"Query result:\n{result?.Text}");
        Assert.IsNotNull(result);
        Assert.AreEqual(4UL, result.RowsRead);
        Assert.AreNotEqual(0UL, result.BytesRead);
        StringAssert.StartsWith(result.Text,
            """
            "Name","Age","City"
            """);
        // the path reached the engine unchanged, though it is not ASCII
        Assert.IsTrue(Directory.EnumerateFileSystemEntries(dataPath).Any());
    }

    [TestMethod]
    public void SessionTest()
    {
        using var s = new Session
        {
            Format = "PrettyCompact",
            LogLevel = "trace",
        };
        var nr = "xyz";

        var result = s.Query($"select version()");
        Console.WriteLine($"Error message:\n{result?.ErrorMessage}");
        Console.WriteLine($"Query result:\n{result?.Text}");
        //Assert.IsNull(s.Query($"select version()")?.ErrorMessage);

        StringAssert.Contains(s.Query($"SHOW DATABASES")?.Text, "default");
        StringAssert.Contains(s.Query($"SELECT currentDatabase()")?.Text, "default");
        Assert.AreEqual("", s.Query($"SHOW TABLES")?.Text);

        var r1 = s.Query($"DROP DATABASE IF EXISTS db_{nr}");
        Assert.IsNotNull(r1);
        Assert.IsNull(r1.Text);
        Assert.IsNull(r1.ErrorMessage);

        var r2 = s.Query($"CREATE DATABASE IF NOT EXISTS db_{nr} ENGINE = Atomic");
        Assert.IsNotNull(r2);
        Assert.IsNull(r2.Text);
        Assert.IsNull(r2.ErrorMessage);

        var r3 = s.Query($"CREATE TABLE IF NOT EXISTS db_{nr}.log_table_{nr} (x String, y Int) ENGINE = Log;");
        Assert.IsNotNull(r3);
        Assert.IsNull(r3.Text);
        Assert.IsNull(r3.ErrorMessage);

        var r4 = s.Query($"INSERT INTO db_{nr}.log_table_{nr} VALUES ('a', 1), ('b', 3), ('c', 2), ('d', 5);");
        Assert.IsNotNull(r4);
        Assert.IsNull(r4.Text);
        Assert.IsNull(r4.ErrorMessage);

        var r5 = s.Query($"SELECT * FROM db_{nr}.log_table_{nr}", "TabSeparatedWithNames");
        Assert.IsNotNull(r5);
        Assert.AreEqual("x\ty\na\t1\nb\t3\nc\t2\nd\t5\n", r5.Text);
        Assert.IsNull(r5.ErrorMessage);

        var r6 = s.Query($"CREATE VIEW db_{nr}.view_{nr} AS SELECT * FROM db_{nr}.log_table_{nr} LIMIT 4;");
        Assert.IsNotNull(r6);
        Assert.IsNull(r6.Text);
        Assert.IsNull(r6.ErrorMessage);

        var r7 = s.Query($"SELECT * FROM db_{nr}.view_{nr}", "TabSeparatedWithNames");
        Assert.IsNotNull(r7);
        Assert.AreEqual("x\ty\na\t1\nb\t3\nc\t2\nd\t5\n", r7.Text);
        Assert.IsNull(r7.ErrorMessage);

        s.Query($"DROP DATABASE IF EXISTS db_{nr}");
    }

    [TestMethod]
    public void InMemoryDirectoryTest()
    {
        // the in-memory engine keeps nothing in the working directory
        if (Directory.Exists(":memory:"))
            Directory.Delete(":memory:", true);
        using var s = new Session { DataPath = ":memory:" };
        Assert.AreEqual("1\n", s.Query("SELECT 1")?.Text);
        Assert.AreEqual("1\n", ChDb.Query("SELECT 1")?.Text);
        Assert.IsFalse(Directory.Exists(":memory:"));
    }

    [TestMethod]
    public void SettingsIsolationTest()
    {
        // SET changes the settings of its own session only, and of a stateless query only until it ends
        using var s1 = new Session { DataPath = ":memory:" };
        using var s2 = new Session { DataPath = ":memory:" };
        var set = s1.Query("SET log_comment = 's1'");
        Assert.IsNotNull(set);
        Assert.IsNull(set.ErrorMessage);
        Assert.AreEqual("stateless\n", ChDb.Query("SET log_comment = 'stateless'; SELECT getSetting('log_comment')")?.Text);
        Assert.AreEqual("s1\n", s1.Query("SELECT getSetting('log_comment')")?.Text);
        Assert.AreEqual("\n", s2.Query("SELECT getSetting('log_comment')")?.Text);
        Assert.AreEqual("\n", ChDb.Query("SELECT getSetting('log_comment')")?.Text);
        // a copy has a connection of its own: it neither sees nor closes the original's
        var copy = s1 with { LogLevel = "debug" };
        Assert.AreEqual("\n", copy.Query("SELECT getSetting('log_comment')")?.Text);
        copy.Dispose();
        Assert.AreEqual("s1\n", s1.Query("SELECT getSetting('log_comment')")?.Text);
    }

    [TestMethod]
    public void UndisposedSessionTest()
    {
        // a session that is never disposed gives its connection back once it is collected
        var open = (ICollection)typeof(ChDb).Assembly.GetType("ChDb.Connection")!
            .GetField("Open", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.AreEqual("1\n", ChDb.Query("SELECT 1")?.Text);
        var before = open.Count;
        for (var i = 0; i < 20; i++)
            QueryWithoutDispose();
        for (var i = 0; i < 5 && open.Count > before; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.AreEqual(before, open.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void QueryWithoutDispose() =>
        Assert.AreEqual("1\n", new Session { DataPath = ":memory:" }.Query("SELECT 1")?.Text);
}
