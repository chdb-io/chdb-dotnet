using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace ChDb;

[TestClass]
public class ScalarFunctionTest
{
    // the functions are registered for the process: every test drops the ones it registers
    private readonly List<string> _registered = new();

    private string Name(string name)
    {
        _registered.Add(name);
        return name;
    }

    [TestCleanup]
    public void DropFunctions()
    {
        foreach (var name in _registered)
        {
            try
            {
                ChDb.DropScalarFunction(name);
            }
            catch (InvalidOperationException e) when (e.Message.Contains("is not registered"))
            {
                // a registration that failed has failed its test already
            }
        }
    }

    private static string Query(string sql)
    {
        var result = ChDb.Query(sql, "CSV");
        Assert.IsNotNull(result);
        Assert.IsNull(result.ErrorMessage, sql);
        return result.Text ?? "";
    }

    private static string QueryError(string sql)
    {
        var result = ChDb.Query(sql, "CSV");
        Assert.IsNotNull(result);
        Assert.IsNotNull(result.ErrorMessage, $"{sql} returned {result.Text}");
        return result.ErrorMessage;
    }

    private static int Live => (int)Internal("ChDb.ScalarFunctions", "Live");

    private static long Unreleased => (long)Internal("ChDb.ResultColumn", "Unreleased");

    private static object Internal(string type, string field) =>
        typeof(ChDb).Assembly.GetType(type)!.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [TestMethod]
    public void RowFunctionTest()
    {
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_plus_one"), x => x + 1);
        ChDb.RegisterScalarFunction<string, string>(Name("dotnet_upper"), s => s.ToUpperInvariant());
        ChDb.RegisterScalarFunction(Name("dotnet_add"), (long a, long b) => a + b);
        ChDb.RegisterScalarFunction(Name("dotnet_clamp"), (int value, int min, int max) => Math.Clamp(value, min, max));
        ChDb.RegisterScalarFunction(Name("dotnet_join"), (string a, long b, double c, bool d) => $"{a}|{b}|{c.ToString(CultureInfo.InvariantCulture)}|{d}");

        Assert.AreEqual("1\n2\n3\n", Query("SELECT dotnet_plus_one(toInt64(number)) FROM numbers(3)"));
        Assert.AreEqual("\"Int64\"\n", Query("SELECT toTypeName(dotnet_plus_one(1))"));
        // an Int32 converts to the declared Int64 without loss, a UInt64 does not
        Assert.AreEqual("-4\n", Query("SELECT dotnet_plus_one(toInt32(-5))"));
        StringAssert.Contains(QueryError("SELECT dotnet_plus_one(number) FROM numbers(1)"), "does not convert to the declared Int64");
        Assert.AreEqual("\"HÉLLO\",\"0\"\n\"HÉLLO\",\"1\"\n", Query("SELECT dotnet_upper('héllo'), dotnet_upper(toString(number)) FROM numbers(2)"));
        Assert.AreEqual("42\n", Query("SELECT dotnet_add(40, 2)"));
        Assert.AreEqual("3\n3\n3\n3\n4\n5\n6\n7\n7\n7\n", Query("SELECT dotnet_clamp(toInt32(number), 3, 7) FROM numbers(10)"));
        Assert.AreEqual("\"x|7|2.5|True\"\n", Query("SELECT dotnet_join('x', 7, 2.5, true)"));
    }

    [TestMethod]
    public void ManyBatchesOnManyThreadsTest()
    {
        var calls = 0L;
        var threads = new ConcurrentDictionary<int, bool>();
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_counted"), x =>
        {
            Interlocked.Increment(ref calls);
            threads[Environment.CurrentManagedThreadId] = true;
            return x + 1;
        });
        Assert.AreEqual("2000001000000\n", Query("SELECT sum(dotnet_counted(toInt64(number))) FROM numbers(2000000) SETTINGS max_threads = 8"));
        Assert.AreEqual(2000000L, Interlocked.Read(ref calls));

        threads.Clear();
        Assert.AreEqual("500000500000\n",
            Query("SELECT sum(dotnet_counted(toInt64(number))) FROM numbers_mt(1000000) SETTINGS max_threads = 8, max_block_size = 8192"));
        Assert.IsTrue(threads.Count > 1, $"the function ran on {threads.Count} thread");
    }

    [TestMethod]
    public void ConcurrentQueriesTest()
    {
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_twice"), x => 2 * x);
        // queries from several threads, through sessions and stateless queries, while functions come and go
        var queries = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            using var session = new Session { DataPath = ":memory:" };
            for (var j = 0; j < 5; j++)
            {
                var sql = $"SELECT sum(dotnet_twice(toInt64(number))) FROM numbers_mt({100000 * (i + 1)}) SETTINGS max_threads = 4";
                var expected = $"{100000L * (i + 1) * (100000L * (i + 1) - 1)}\n";
                Assert.AreEqual(expected, j % 2 == 0 ? session.Query(sql, "CSV")?.Text : Query(sql));
            }
        })).ToList();
        queries.Add(Task.Run(() =>
        {
            for (var j = 0; j < 20; j++)
            {
                ChDb.RegisterScalarFunction<long, long>("dotnet_transient", x => x);
                ChDb.DropScalarFunction("dotnet_transient");
            }
        }));
        Assert.IsTrue(Task.WaitAll(queries.ToArray(), TimeSpan.FromMinutes(2)));
    }

    [TestMethod]
    public void TypesTest()
    {
        ChDb.RegisterScalarFunction<bool, bool>(Name("dotnet_bool"), x => !x);
        ChDb.RegisterScalarFunction<sbyte, sbyte>(Name("dotnet_int8"), x => x);
        ChDb.RegisterScalarFunction<short, short>(Name("dotnet_int16"), x => x);
        ChDb.RegisterScalarFunction<int, int>(Name("dotnet_int32"), x => x);
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_int64"), x => x);
        ChDb.RegisterScalarFunction<byte, byte>(Name("dotnet_uint8"), x => x);
        ChDb.RegisterScalarFunction<ushort, ushort>(Name("dotnet_uint16"), x => x);
        ChDb.RegisterScalarFunction<uint, uint>(Name("dotnet_uint32"), x => x);
        ChDb.RegisterScalarFunction<ulong, ulong>(Name("dotnet_uint64"), x => x);
        ChDb.RegisterScalarFunction<float, float>(Name("dotnet_float32"), x => x / 2);
        ChDb.RegisterScalarFunction<double, double>(Name("dotnet_float64"), x => x / 2);
        ChDb.RegisterScalarFunction<decimal, decimal>(Name("dotnet_decimal"), x => x * 2);
        ChDb.RegisterScalarFunction<Guid, Guid>(Name("dotnet_uuid"), x => x);
        ChDb.RegisterScalarFunction<Guid, string>(Name("dotnet_uuid_text"), x => x.ToString());

        Assert.AreEqual("false,true,\"Bool\"\n", Query("SELECT dotnet_bool(true), dotnet_bool(false), toTypeName(dotnet_bool(true))"));
        Assert.AreEqual("-128,127,\"Int8\"\n", Query("SELECT dotnet_int8(toInt8(-128)), dotnet_int8(toInt8(127)), toTypeName(dotnet_int8(toInt8(0)))"));
        Assert.AreEqual("-32768,32767,\"Int16\"\n", Query("SELECT dotnet_int16(toInt16(-32768)), dotnet_int16(toInt16(32767)), toTypeName(dotnet_int16(0))"));
        Assert.AreEqual("-2147483648,2147483647,\"Int32\"\n",
            Query("SELECT dotnet_int32(toInt32(-2147483648)), dotnet_int32(toInt32(2147483647)), toTypeName(dotnet_int32(0))"));
        Assert.AreEqual("-9223372036854775808,9223372036854775807,\"Int64\"\n",
            Query("SELECT dotnet_int64(toInt64('-9223372036854775808')), dotnet_int64(toInt64('9223372036854775807')), toTypeName(dotnet_int64(0))"));
        Assert.AreEqual("255,\"UInt8\"\n", Query("SELECT dotnet_uint8(toUInt8(255)), toTypeName(dotnet_uint8(0))"));
        Assert.AreEqual("65535,\"UInt16\"\n", Query("SELECT dotnet_uint16(toUInt16(65535)), toTypeName(dotnet_uint16(0))"));
        Assert.AreEqual("4294967295,\"UInt32\"\n", Query("SELECT dotnet_uint32(toUInt32(4294967295)), toTypeName(dotnet_uint32(0))"));
        Assert.AreEqual("18446744073709551615,\"UInt64\"\n", Query("SELECT dotnet_uint64(toUInt64('18446744073709551615')), toTypeName(dotnet_uint64(0))"));
        // numbers() is UInt64, which a UInt64 parameter takes as it is
        Assert.AreEqual("45\n", Query("SELECT sum(dotnet_uint64(number)) FROM numbers(10)"));
        Assert.AreEqual("0.75,\"Float32\"\n", Query("SELECT dotnet_float32(toFloat32(1.5)), toTypeName(dotnet_float32(0))"));
        Assert.AreEqual("1.25,\"Float64\"\n", Query("SELECT dotnet_float64(2.5), toTypeName(dotnet_float64(0))"));
        Assert.AreEqual("-24.68,\"Decimal(38, 18)\"\n", Query("SELECT dotnet_decimal(toDecimal64('-12.34', 2)), toTypeName(dotnet_decimal(1))"));
        Assert.AreEqual("\"123e4567-e89b-12d3-a456-426614174000\",\"UUID\",\"123e4567-e89b-12d3-a456-426614174000\"\n",
            Query("WITH toUUID('123e4567-e89b-12d3-a456-426614174000') AS u SELECT dotnet_uuid(u), toTypeName(dotnet_uuid(u)), dotnet_uuid_text(u)"));
    }

    [TestMethod]
    public void ExplicitTypesTest()
    {
        // an integer parameter takes any integer argument that fits it, and a result converts to the declared type
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_times_hundred"), x => x * 100,
            new ScalarFunctionOptions { ArgumentTypes = ["UInt8"], ReturnType = "UInt8" });
        Assert.AreEqual("200,\"UInt8\"\n", Query("SELECT dotnet_times_hundred(2), toTypeName(dotnet_times_hundred(2))"));
        StringAssert.Contains(QueryError("SELECT dotnet_times_hundred(3)"), "while converting the result of Scalar function 'dotnet_times_hundred'");
        // a parameter that is too small for an argument fails the query with the value
        ChDb.RegisterScalarFunction<byte, int>(Name("dotnet_narrow"), x => x, new ScalarFunctionOptions { ArgumentTypes = ["Int64"] });
        Assert.AreEqual("255\n", Query("SELECT dotnet_narrow(255)"));
        StringAssert.Contains(QueryError("SELECT dotnet_narrow(256)"), "Argument 1 holds 256, which does not fit Byte");
        // an object parameter takes the CLR type of its argument
        ChDb.RegisterScalarFunction<object, string>(Name("dotnet_type_name"), x => x.GetType().Name,
            new ScalarFunctionOptions { ArgumentTypes = ["Int32"] });
        Assert.AreEqual("\"Int32\"\n", Query("SELECT dotnet_type_name(1)"));
        // decimals of a scale beyond System.Decimal's, results parsed from text
        ChDb.RegisterScalarFunction<decimal, decimal>(Name("dotnet_decimal_scale"), x => x,
            new ScalarFunctionOptions { ArgumentTypes = ["Decimal(76, 30)"], ReturnType = "Decimal(18, 4)" });
        Assert.AreEqual("1.5,\"Decimal(18, 4)\"\n", Query("SELECT dotnet_decimal_scale(toDecimal256('1.5', 30)), toTypeName(dotnet_decimal_scale(1))"));
        StringAssert.Contains(QueryError("SELECT dotnet_decimal_scale(toDecimal256('0.000000000000000000000000000001', 30))"), "does not fit Decimal");
        // a FixedString as bytes, a Guid result as a String
        ChDb.RegisterScalarFunction<byte[], string>(Name("dotnet_hex"), x => BitConverter.ToString(x),
            new ScalarFunctionOptions { ArgumentTypes = ["FixedString(3)"] });
        Assert.AreEqual("\"61-62-00\"\n", Query("SELECT dotnet_hex(toFixedString('ab', 3))"));
        ChDb.RegisterScalarFunction(Name("dotnet_new_uuid"), () => new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"),
            new ScalarFunctionOptions { ReturnType = "String" });
        Assert.AreEqual("\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"String\"\n", Query("SELECT dotnet_new_uuid(), toTypeName(dotnet_new_uuid())"));
    }

    [TestMethod]
    public void DateTimeTest()
    {
        ChDb.RegisterScalarFunction<DateTime, DateTime>(Name("dotnet_next_day"), d => d.AddDays(1));
        ChDb.RegisterScalarFunction<DateTime, string>(Name("dotnet_iso"), d => $"{d:o} {d.Kind}");
        ChDb.RegisterScalarFunction<DateTime, DateTime>(Name("dotnet_next_date"), d => d.AddDays(1),
            new ScalarFunctionOptions { ArgumentTypes = ["Date"], ReturnType = "Date" });
        ChDb.RegisterScalarFunction<DateTime, string>(Name("dotnet_date32_iso"), d => $"{d:o} {d.Kind}",
            new ScalarFunctionOptions { ArgumentTypes = ["Date32"] });
        ChDb.RegisterScalarFunction(Name("dotnet_local_noon"), () => new DateTime(2024, 2, 29, 12, 0, 0, DateTimeKind.Local),
            new ScalarFunctionOptions { ReturnType = "DateTime('UTC')" });

        Assert.AreEqual("\"2024-02-29 12:34:56.789000\",\"DateTime64(6)\"\n",
            Query("WITH toDateTime64('2024-02-28 12:34:56.789', 3, 'UTC') AS d SELECT toTimeZone(dotnet_next_day(d), 'UTC'), toTypeName(dotnet_next_day(d))"));
        // an instant whatever the time zone of its column, as a UTC DateTime
        Assert.AreEqual("\"2024-01-01T19:04:05.0000000Z Utc\"\n", Query("SELECT dotnet_iso(toDateTime('2024-01-02 03:04:05', 'Asia/Shanghai'))"));
        Assert.AreEqual("\"1969-12-31T23:59:59.9999990Z Utc\"\n", Query("SELECT dotnet_iso(toDateTime64('1969-12-31 23:59:59.999999', 6, 'UTC'))"));
        // a date as its midnight in UTC
        Assert.AreEqual("\"2024-03-01\",\"Date\"\n", Query("SELECT dotnet_next_date(toDate('2024-02-29')), toTypeName(dotnet_next_date(toDate('2024-02-29')))"));
        Assert.AreEqual("\"1900-01-02T00:00:00.0000000Z Utc\"\n", Query("SELECT dotnet_date32_iso(toDate32('1900-01-02'))"));
        var noon = new DateTime(2024, 2, 29, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.AreEqual($"\"{noon:yyyy-MM-dd HH:mm:ss}\"\n", Query("SELECT dotnet_local_noon()"));
    }

    [TestMethod]
    public void NullHandlingTest()
    {
        var rows = 0L;
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_plus_one"), x =>
        {
            Interlocked.Increment(ref rows);
            return x + 1;
        });
        // a row with a NULL argument yields NULL without a call, and the result can be NULL
        Assert.AreEqual("\\N\n2\n\\N\n4\n", Query("SELECT dotnet_plus_one(if(number % 2 = 0, NULL, toInt64(number))) FROM numbers(4)"));
        Assert.AreEqual(2L, Interlocked.Read(ref rows));
        Assert.AreEqual("\"Nullable(Int64)\"\n", Query("SELECT toTypeName(dotnet_plus_one(toNullable(toInt64(1))))"));

        // a nullable parameter takes the NULLs, and the result type stays as declared
        ChDb.RegisterScalarFunction<long?, string>(Name("dotnet_describe"), x => x.HasValue ? $"value {x}" : "nothing");
        Assert.AreEqual("\"nothing\",\"String\"\n\"value 1\",\"String\"\n",
            Query("SELECT dotnet_describe(if(number = 0, NULL, toInt64(number))), toTypeName(dotnet_describe(NULL)) FROM numbers(2)"));
        // a string takes NULLs as null when the function is declared to handle them
        ChDb.RegisterScalarFunction<string, string>(Name("dotnet_or_default"), s => s ?? "was null",
            new ScalarFunctionOptions { HandlesNulls = true });
        Assert.AreEqual("\"a\"\n\"was null\"\n", Query("SELECT dotnet_or_default(if(number = 1, NULL, 'a')) FROM numbers(2)"));
        // then a NULL for a parameter that cannot take it fails the query
        ChDb.RegisterScalarFunction<long?, long, long>(Name("dotnet_coalesce_add"), (a, b) => (a ?? 0) + b);
        Assert.AreEqual("5\n", Query("SELECT dotnet_coalesce_add(NULL, 5)"));
        StringAssert.Contains(QueryError("SELECT dotnet_coalesce_add(1, NULL)"),
            "Argument 2 is NULL, which a parameter of type Int64 cannot take: make it Int64? to take NULLs");
    }

    [TestMethod]
    public void NullableResultTest()
    {
        ChDb.RegisterScalarFunction<long, long?>(Name("dotnet_maybe_double"), x => x > 3 ? x * 2 : null);
        Assert.AreEqual("\\N\n\\N\n8\n10\n", Query("SELECT dotnet_maybe_double(toInt64(number)) FROM numbers(2, 4)"));
        Assert.AreEqual("\"Nullable(Int64)\"\n", Query("SELECT toTypeName(dotnet_maybe_double(1))"));
        ChDb.RegisterScalarFunction<long, string?>(Name("dotnet_words"), x => x switch { 1 => "one", 2 => "two", _ => null },
            new ScalarFunctionOptions { ReturnType = "Nullable(String)" });
        Assert.AreEqual("\"one\"\n\"two\"\n\\N\n", Query("SELECT dotnet_words(toInt64(number)) FROM numbers(1, 3)"));
        // a NULL for a type that cannot hold one fails the query
        ChDb.RegisterScalarFunction<long, string?>(Name("dotnet_words_strict"), x => x == 1 ? "one" : null);
        StringAssert.Contains(QueryError("SELECT dotnet_words_strict(2)"), "Cannot convert NULL value to non-Nullable type");
    }

    [TestMethod]
    public void VolatileTest()
    {
        var counter = 0L;
        Func<long> next = () => Interlocked.Increment(ref counter);
        // without parameters a function is not pure by default, so it runs for every row
        ChDb.RegisterScalarFunction(Name("dotnet_next"), next);
        ChDb.RegisterScalarFunction(Name("dotnet_next_constant"), next, new ScalarFunctionOptions { IsPureFunction = true });
        Assert.AreEqual("5,1\n", Query("SELECT count(DISTINCT dotnet_next()), count(DISTINCT dotnet_next_constant()) FROM numbers(5)"));

        // with parameters it is deterministic by default, so a call with constant arguments is evaluated once
        var calls = 0L;
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_deterministic"), x => Interlocked.Increment(ref calls));
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_volatile"), x => Interlocked.Increment(ref calls),
            new ScalarFunctionOptions { IsPureFunction = false });
        Assert.AreEqual("1\n", Query("SELECT count(DISTINCT dotnet_deterministic(1)) FROM numbers(5)"));
        Assert.AreEqual(1L, Interlocked.Exchange(ref calls, 0));
        Assert.AreEqual("5\n", Query("SELECT count(DISTINCT dotnet_volatile(1)) FROM numbers(5)"));
        Assert.AreEqual(5L, Interlocked.Read(ref calls));
    }

    [TestMethod]
    public void BinaryStringsTest()
    {
        // a byte[] parameter takes strings as bytes, which need not be UTF-8
        ChDb.RegisterScalarFunction<byte[], long>(Name("dotnet_byte_length"), b => b.Length);
        ChDb.RegisterScalarFunction<byte[], byte[]>(Name("dotnet_reverse"), b => Enumerable.Reverse(b).ToArray());
        Assert.AreEqual("3,6\n", Query("SELECT dotnet_byte_length(unhex('FF00FF')), dotnet_byte_length('héllo')"));
        Assert.AreEqual("\"FF0001\"\n", Query("SELECT hex(dotnet_reverse(unhex('0100FF')))"));
        // a string parameter takes UTF-8 only: chDB checks it, unless the strings are binary...
        ChDb.RegisterScalarFunction<string, long>(Name("dotnet_length"), s => s.Length);
        StringAssert.Contains(QueryError("SELECT dotnet_length(unhex('FF'))"), "not valid UTF-8");
        // ...when the binding does
        ChDb.RegisterScalarFunction<string, long>(Name("dotnet_binary_length"), s => s.Length, new ScalarFunctionOptions { BinaryStrings = true });
        Assert.AreEqual("5\n", Query("SELECT dotnet_binary_length('héllo')"));
        StringAssert.Contains(QueryError("SELECT dotnet_binary_length(unhex('FF'))"), "Argument 1 is not valid UTF-8 in row 0: take it as byte[]");
    }

    [TestMethod]
    public void ErrorTest()
    {
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_fail_on_zero"), x => x == 0 ? throw new InvalidOperationException("zero is not allowed") : x);
        var error = QueryError("SELECT dotnet_fail_on_zero(toInt64(number)) FROM numbers(2)");
        StringAssert.Contains(error, "System.InvalidOperationException: zero is not allowed");
        StringAssert.Contains(error, "UDF_EXECUTION_FAILED");
        // short-circuit evaluation hands the function only the rows its branch takes
        Assert.AreEqual("-1\n1\n", Query("SELECT if(number > 0, dotnet_fail_on_zero(toInt64(number)), -1) FROM numbers(2)"));
        // the process and its sessions keep working
        Assert.AreEqual("1\n", Query("SELECT 1"));

        // an exception in a later batch, with its inner exception
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_fail_late"), x => x < 150000 ? x
            : throw new ArgumentException("too late", new FormatException("inner cause")));
        StringAssert.Contains(QueryError("SELECT sum(dotnet_fail_late(toInt64(number))) FROM numbers(200000)"),
            "System.ArgumentException: too late ---> System.FormatException: inner cause");
        // what the binding cannot write fails the query too
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_bad_write"), (_, writer, rows) => writer.WriteValue("text", 0));
        StringAssert.Contains(QueryError("SELECT dotnet_bad_write(1)"), "A scalar function returning Int64 cannot write String");
        // a message longer than chDB's buffer is cut at a character
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_long_message"), _ => throw new Exception(new string('é', 5000)));
        var longError = QueryError("SELECT dotnet_long_message(1)");
        StringAssert.Contains(longError, "System.Exception: éé");
        Assert.IsFalse(longError.Contains('\uFFFD'), longError);
        // arguments that the binding cannot read
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_array"), x => x, new ScalarFunctionOptions { ArgumentTypes = ["Array(Int64)"] });
        StringAssert.Contains(QueryError("SELECT dotnet_array([1])"), "Argument 1 (Array(Int64)) arrives as Arrow type '+l', which a scalar function cannot read");
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_from_string"), x => x, new ScalarFunctionOptions { ArgumentTypes = ["String"] });
        StringAssert.Contains(QueryError("SELECT dotnet_from_string('1')"), "Argument 1 (String) arrives as Arrow type 'u', which a scalar function cannot read as Int64");
    }

    [TestMethod]
    public void RegistrationErrorTest()
    {
        var live = Live;
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_identity"), x => x);
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("dotnet_identity", x => x)).Message, "is already registered");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("plus", x => x)).Message, "a built-in function with that name already exists");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("LOWER", x => x)).Message, "a built-in function with that name already exists");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("sum", x => x)).Message, "an aggregate function with that name already exists");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("dotnet_bad_type", x => x, new ScalarFunctionOptions { ArgumentTypes = ["NotAType"] })).Message, "NotAType");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() =>
            ChDb.RegisterScalarFunction<long, long>("dotnet_bad_return", x => x, new ScalarFunctionOptions { ReturnType = "AggregateFunction(sum, UInt64)" })).Message,
            "has no Arrow form");
        // a SQL function cannot take the name either
        StringAssert.Contains(QueryError("CREATE FUNCTION dotnet_identity AS x -> x"), "registered through the C API already exists");

        // what the binding refuses before chDB sees it
        Assert.ThrowsExactly<ArgumentNullException>(() => ChDb.RegisterScalarFunction<long, long>(null!, x => x));
        Assert.ThrowsExactly<ArgumentNullException>(() => ChDb.RegisterScalarFunction("dotnet_no_function", (Func<long, long>)null!));
        Assert.ThrowsExactly<ArgumentException>(() => ChDb.RegisterScalarFunction<long, long>("", x => x));
        Assert.ThrowsExactly<ArgumentException>(() => ChDb.RegisterScalarFunction<long, long>("dotnet_\0nul", x => x));
        Assert.ThrowsExactly<ArgumentException>(() =>
            ChDb.RegisterScalarFunction<long, long>("dotnet_two_types", x => x, new ScalarFunctionOptions { ArgumentTypes = ["Int64", "Int64"] }));
        Assert.ThrowsExactly<ArgumentException>(() => ChDb.RegisterScalarFunction<TimeSpan, long>("dotnet_time_span", x => x.Ticks));
        Assert.ThrowsExactly<ArgumentException>(() => ChDb.RegisterScalarFunction<long, TimeSpan>("dotnet_time_span", x => TimeSpan.Zero));
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() =>
            ChDb.RegisterScalarFunction<object, long>("dotnet_any", x => 1)).Message, "has no default ClickHouse type");
        // none of them kept its state
        Assert.AreEqual(live + 1, Live);
    }

    [TestMethod]
    public void DropTest()
    {
        var live = Live;
        var captured = RegisterCapturing("dotnet_dropped");
        Assert.AreEqual(live + 1, Live);
        Assert.AreEqual("2\n", Query("SELECT dotnet_dropped(1)"));

        ChDb.DropScalarFunction("dotnet_dropped");
        StringAssert.Contains(QueryError("SELECT dotnet_dropped(1)"), "UNKNOWN_FUNCTION");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => ChDb.DropScalarFunction("dotnet_dropped")).Message, "is not registered");
        // chDB destroyed the registration, so nothing holds the function anymore
        Assert.AreEqual(live, Live);
        for (var i = 0; i < 5 && captured.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.IsFalse(captured.IsAlive);

        // the name is free again
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_dropped"), x => x + 2);
        Assert.AreEqual("3\n", Query("SELECT dotnet_dropped(1)"));
    }

    [TestMethod]
    public void DropWhileRunningTest()
    {
        var live = Live;
        using var entered = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        ChDb.RegisterScalarFunction<long, long>("dotnet_dropped_while_running", x =>
        {
            entered.Set();
            proceed.Wait();
            return x + 1;
        });
        var query = Task.Run(() => Query("SELECT sum(dotnet_dropped_while_running(toInt64(number))) FROM numbers(10) SETTINGS max_threads = 1"));
        Assert.IsTrue(entered.Wait(TimeSpan.FromMinutes(1)));
        // the drop does not wait for the query, which finishes with the function
        ChDb.DropScalarFunction("dotnet_dropped_while_running");
        Assert.AreEqual(live + 1, Live);
        proceed.Set();
        Assert.AreEqual("55\n", query.Result);
        // and chDB destroys it once the query is done with it
        Assert.AreEqual(live, Live);
        StringAssert.Contains(QueryError("SELECT dotnet_dropped_while_running(1)"), "UNKNOWN_FUNCTION");
    }

    // registers a function holding an object, and returns a weak reference to that object
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RegisterCapturing(string name)
    {
        var state = new object();
        ChDb.RegisterScalarFunction<long, long>(name, x => x + (state.GetHashCode() == 0 ? 0 : 1));
        return new WeakReference(state);
    }

    [TestMethod]
    public void BatchFunctionTest()
    {
        var batches = 0L;
        IScalarFunctionReader? kept = null;
        ChDb.RegisterScalarFunction<long, long, long>(Name("dotnet_batch_add"), (readers, writer, rows) =>
        {
            Interlocked.Increment(ref batches);
            Assert.AreEqual(typeof(long), readers[0].ClrType);
            for (var row = 0; row < rows; row++)
                writer.WriteValue(readers[0].GetValue<long>(row) + readers[1].GetValue<long>(row), row);
            kept = readers[0];
        });
        Assert.AreEqual("20000100000\n", Query("SELECT sum(dotnet_batch_add(toInt64(number), 1)) FROM numbers(200000)"));
        Assert.IsTrue(Interlocked.Read(ref batches) >= 2, $"{batches} batches");
        // the arguments are chDB's, and valid during the call only
        Assert.ThrowsExactly<ObjectDisposedException>(() => kept!.GetValue<long>(0));

        // a row that is not written is NULL, and the values of the arguments come as their CLR types
        ChDb.RegisterScalarFunction<object, string>(Name("dotnet_batch_describe"), (readers, writer, rows) =>
        {
            for (var row = 0; row < rows; row++)
            {
                if (row % 3 == 1)
                    writer.WriteNull(row);
                else if (row % 3 == 2)
                    writer.WriteValue(readers[0].IsValid(row) ? FormattableString.Invariant($"{readers[0].GetValue(row)} ({readers[0].ClrType.Name})") : "null", row);
            }
        }, new ScalarFunctionOptions { ArgumentTypes = ["Nullable(Float64)"], ReturnType = "Nullable(String)", HandlesNulls = true });
        Assert.AreEqual("\\N\n\\N\n\"2.5 (Double)\"\n\\N\n\\N\n\"null\"\n",
            Query("SELECT dotnet_batch_describe(if(number = 5, NULL, number + 0.5)) FROM numbers(6)"));

        // without parameters, a writer and the number of rows
        ChDb.RegisterScalarFunction<long>(Name("dotnet_batch_rows"), (writer, rows) =>
        {
            for (var row = 0; row < rows; row++)
                writer.WriteValue(rows, row);
        });
        Assert.AreEqual("3\n3\n3\n", Query("SELECT dotnet_batch_rows() FROM numbers(3)"));
        // rows outside the batch are refused
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_batch_past_end"), (readers, writer, rows) => writer.WriteValue(1L, rows));
        StringAssert.Contains(QueryError("SELECT dotnet_batch_past_end(1)"), "The batch has 1 rows");
    }

    [TestMethod]
    public void ProcessWideTest()
    {
        ChDb.RegisterScalarFunction<string, string>(Name("dotnet_greet"), s => $"hello {s}");
        // in a session, which has a connection of its own
        using (var session = new Session { DataPath = ":memory:" })
            Assert.AreEqual("\"hello session\"\n", session.Query("SELECT dotnet_greet('session')", "CSV")?.Text);
        // and in an engine started on another data path after closing every connection to the in-memory one
        var path = Path.Combine(Path.GetTempPath(), $"chdb_udf_{Guid.NewGuid():N}");
        try
        {
            using var session = new Session { DataPath = path, IsTemp = false };
            Assert.AreEqual("\"hello disk\"\n", session.Query("SELECT dotnet_greet('disk')", "CSV")?.Text);
        }
        finally
        {
            Assert.AreEqual("\"hello again\"\n", Query("SELECT dotnet_greet('again')"));
            Directory.Delete(path, true);
        }
    }

    [TestMethod]
    public void CallIntoChDbTest()
    {
        // a function that calls into chDB fails its query instead of waiting for the query to finish
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_nested_query"), x => long.Parse(ChDb.Query("SELECT 1")!.Text!));
        StringAssert.Contains(QueryErrorInTime("SELECT dotnet_nested_query(toInt64(number)) FROM numbers(3)"),
            "System.InvalidOperationException: A scalar function must not call into chDB: it runs inside a query, which waits for it");
        // on the thread that runs the query too, which evaluates a constant call
        StringAssert.Contains(QueryErrorInTime("SELECT dotnet_nested_query(1)"), "A scalar function must not call into chDB");
        // and from a task it starts
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_nested_task"), x => Task.Run(() => ChDb.Query("SELECT 1")).Result is null ? 0 : 1);
        StringAssert.Contains(QueryErrorInTime("SELECT dotnet_nested_task(toInt64(number)) FROM numbers(3)"), "A scalar function must not call into chDB");
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_nested_register"), x =>
        {
            ChDb.RegisterScalarFunction<long, long>("dotnet_never_registered", y => y);
            return x;
        });
        StringAssert.Contains(QueryErrorInTime("SELECT dotnet_nested_register(toInt64(number)) FROM numbers(3)"), "A scalar function must not call into chDB");
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_nested_drop"), x =>
        {
            ChDb.DropScalarFunction("dotnet_nested_query");
            return x;
        });
        StringAssert.Contains(QueryErrorInTime("SELECT dotnet_nested_drop(toInt64(number)) FROM numbers(3)"), "A scalar function must not call into chDB");
        Assert.AreEqual("1\n", Query("SELECT 1"));
    }

    // a query that may deadlock, which fails the test instead of hanging it
    private static string QueryErrorInTime(string sql)
    {
        var query = Task.Run(() => QueryError(sql));
        Assert.IsTrue(query.Wait(TimeSpan.FromMinutes(1)), $"{sql} did not finish");
        return query.Result;
    }

    [TestMethod]
    public void ResultsReleasedTest()
    {
        ChDb.RegisterScalarFunction<long, string>(Name("dotnet_text"), x => x.ToString(CultureInfo.InvariantCulture));
        ChDb.RegisterScalarFunction<long, long>(Name("dotnet_fail_sometimes"), x => x == 99999 ? throw new Exception("boom") : x);
        Assert.AreEqual("488890\n", Query("SELECT sum(length(dotnet_text(toInt64(number)))) FROM numbers_mt(100000) SETTINGS max_threads = 4"));
        QueryError("SELECT sum(dotnet_fail_sometimes(toInt64(number))) FROM numbers_mt(100000) SETTINGS max_threads = 4");
        // chDB released every result it took over, of the failed query too
        Assert.AreEqual(0L, Unreleased);
    }

    [TestMethod]
    public void LargeStringsTest()
    {
        // a block whose strings exceed one Arrow record batch takes several calls
        var (calls, rows) = (0L, 0L);
        ChDb.RegisterScalarFunction<string, string>(Name("dotnet_echo"), (readers, writer, count) =>
        {
            Interlocked.Increment(ref calls);
            Interlocked.Add(ref rows, count);
            for (var row = 0; row < count; row++)
                writer.WriteValue(readers[0].GetValue<string>(row), row);
        });
        Assert.AreEqual("10050000,100000\n", Query(
            "SELECT sum(length(dotnet_echo(repeat('x', 100 + number % 2)))), count() FROM numbers(100000) " +
            "SETTINGS output_format_arrow_max_record_batch_size_bytes = 65536, max_block_size = 65536, max_threads = 1"));
        Assert.AreEqual(100000L, Interlocked.Read(ref rows));
        Assert.IsTrue(Interlocked.Read(ref calls) >= 4, $"{calls} calls");
        var text = string.Concat(Enumerable.Repeat("😀é", 50000));
        ChDb.RegisterScalarFunction(Name("dotnet_large_text"), () => text, new ScalarFunctionOptions { IsPureFunction = true });
        Assert.AreEqual($"{Encoding.UTF8.GetByteCount(text)}\n", Query("SELECT length(dotnet_large_text())"));
    }
}

[TestClass]
public class ScalarFunctionAbiTest
{
    // CI runs this test against an engine before v26.11.2-rc.3 too, with this variable set
    private static readonly bool EngineWithoutScalarFunctions =
        Environment.GetEnvironmentVariable("CHDB_TEST_ENGINE_WITHOUT_SCALAR_FUNCTIONS") == "1";

    [TestMethod]
    public void RegistrationNeedsTheScalarFunctionAbiTest()
    {
        if (!EngineWithoutScalarFunctions)
        {
            ChDb.RegisterScalarFunction<long, long>("dotnet_abi_check", x => x);
            ChDb.DropScalarFunction("dotnet_abi_check");
            return;
        }
        // the rest of the binding works on an older engine, and registration says why it does not
        Assert.AreEqual("1\n", ChDb.Query("SELECT 1")?.Text);
        var expected = "This libchdb lacks the scalar function ABI (needs v26.11.2-rc.3 or later).";
        Assert.AreEqual(expected, Assert.ThrowsExactly<NotSupportedException>(() => ChDb.RegisterScalarFunction<long, long>("dotnet_abi_check", x => x)).Message);
        Assert.AreEqual(expected, Assert.ThrowsExactly<NotSupportedException>(() => ChDb.DropScalarFunction("dotnet_abi_check")).Message);
        Assert.AreEqual("1\n", ChDb.Query("SELECT 1")?.Text);
    }
}
