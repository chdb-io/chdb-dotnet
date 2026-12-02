using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ChDb;

// Arrow.cs without the engine: arguments read from arrays built the way chDB builds them, and results exported the
// way chDB takes them over.
[TestClass]
public unsafe class ArrowTest
{
    private static readonly DateTime UnixEpoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void LayoutTest()
    {
        // the structs of arrow/c/abi.h on the 64-bit platforms libchdb is built for
        Assert.AreEqual(72, sizeof(ArrowSchema));
        AssertOffsets<ArrowSchema>((nameof(ArrowSchema.Format), 0), (nameof(ArrowSchema.Name), 8), (nameof(ArrowSchema.Metadata), 16),
            (nameof(ArrowSchema.Flags), 24), (nameof(ArrowSchema.ChildCount), 32), (nameof(ArrowSchema.Children), 40),
            (nameof(ArrowSchema.Dictionary), 48), (nameof(ArrowSchema.Release), 56), (nameof(ArrowSchema.PrivateData), 64));
        Assert.AreEqual(80, sizeof(ArrowArray));
        AssertOffsets<ArrowArray>((nameof(ArrowArray.Length), 0), (nameof(ArrowArray.NullCount), 8), (nameof(ArrowArray.Offset), 16),
            (nameof(ArrowArray.BufferCount), 24), (nameof(ArrowArray.ChildCount), 32), (nameof(ArrowArray.Buffers), 40),
            (nameof(ArrowArray.Children), 48), (nameof(ArrowArray.Dictionary), 56), (nameof(ArrowArray.Release), 64),
            (nameof(ArrowArray.PrivateData), 72));
    }

    [TestMethod]
    public void IntegerReadTest()
    {
        // every width reads as every integer type that holds the value, and fails with the value for one that does not
        AssertIntegers("c", NativeArrow.Values<sbyte>(sbyte.MinValue, -1, sbyte.MaxValue));
        AssertIntegers("s", NativeArrow.Values<short>(short.MinValue, short.MaxValue));
        AssertIntegers("i", NativeArrow.Values(int.MinValue, int.MaxValue));
        AssertIntegers("l", NativeArrow.Values(long.MinValue, long.MaxValue));
        AssertIntegers("C", NativeArrow.Values<byte>(0, byte.MaxValue));
        AssertIntegers("S", NativeArrow.Values<ushort>(ushort.MaxValue));
        AssertIntegers("I", NativeArrow.Values(uint.MaxValue));
        AssertIntegers("L", NativeArrow.Values(5UL, ulong.MaxValue));

        // and as the floating-point and decimal types
        using var array = new NativeArrow("L", 1, null, NativeArrow.Values(ulong.MaxValue));
        var column = array.Column(1);
        Assert.AreEqual(1.8446744073709552E19, column.Read<double>(0));
        Assert.AreEqual(1.8446744E19f, column.Read<float>(0));
        Assert.AreEqual(18446744073709551615m, column.Read<decimal>(0));
        Assert.AreEqual("Argument 1 (Test) arrives as Arrow type 'L', which a scalar function cannot read as Boolean.",
            Assert.ThrowsExactly<InvalidCastException>(() => column.Read<bool>(0)).Message);
    }

    [TestMethod]
    public void FloatingPointAndBooleanReadTest()
    {
        using (var array = new NativeArrow("f", 1, null, NativeArrow.Values(1.5f)))
        {
            Assert.AreEqual(1.5f, array.Column(1).Read<float>(0));
            Assert.AreEqual(1.5, array.Column(1).Read<double>(0));
        }
        using (var array = new NativeArrow("g", 2, null, NativeArrow.Values(2.5, 1e300)))
        {
            var column = array.Column(2);
            // a double narrows to a float as C# narrows it, without an error
            Assert.AreEqual(2.5f, column.Read<float>(0));
            Assert.AreEqual(float.PositiveInfinity, column.Read<float>(1));
            Assert.ThrowsExactly<InvalidCastException>(() => column.Read<long>(0));
            Assert.ThrowsExactly<InvalidCastException>(() => column.Read<decimal>(0));
        }
        // a bit per value, from the array's offset on, across bytes
        using (var array = new NativeArrow("b", 10, null, NativeArrow.Bits(true, false, true, true, false, false, false, true, true, false)))
        {
            array.Array->Offset = 3;
            var column = array.Column(7);
            CollectionAssert.AreEqual(new[] { true, false, false, false, true, true, false }, Enumerable.Range(0, 7).Select(column.Read<bool>).ToArray());
            Assert.AreEqual(typeof(bool), column.ClrType);
            Assert.AreEqual(true, column.GetValue(0));
            Assert.ThrowsExactly<InvalidCastException>(() => column.Read<int>(0));
        }
    }

    [TestMethod]
    public void ValidityAndOffsetTest()
    {
        // the array's offset and the struct's both shift the values and the validity bits; a NULL count of -1 means
        // that the bitmap tells
        using var array = new NativeArrow("l", 6, NativeArrow.Bits(true, true, true, true, false, true), NativeArrow.Values(10L, 20L, 30L, 40L, 50L, 60L));
        array.Array->Offset = 1;
        array.Array->NullCount = -1;
        var column = array.Column(3, parentOffset: 2);
        CollectionAssert.AreEqual(new long?[] { 40, null, 60 }, new[] { column.Read<long?>(0), column.Read<long?>(1), column.Read<long?>(2) });
        Assert.AreEqual("Argument 1 is NULL, which a parameter of type Int64 cannot take: make it Int64? to take NULLs.",
            Assert.ThrowsExactly<InvalidOperationException>(() => column.Read<long>(1)).Message);
        // through the reader of a batch function
        Assert.IsTrue(column.IsValid(0));
        Assert.IsFalse(column.IsValid(1));
        Assert.AreEqual(40L, column.GetValue(0));
        Assert.IsNull(column.GetValue(1));
        Assert.IsNull(column.GetValue<long?>(1));
        Assert.AreEqual("Argument 1 is NULL in row 1, which Int64 cannot hold.",
            Assert.ThrowsExactly<InvalidOperationException>(() => column.GetValue<long>(1)).Message);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => column.GetValue(3));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => column.IsValid(-1));
        // and not once the call is over
        column.Close();
        Assert.ThrowsExactly<ObjectDisposedException>(() => column.IsValid(0));
        Assert.ThrowsExactly<ObjectDisposedException>(() => column.GetValue(0));

        // a NULL count of 0 says there are none, whatever the bitmap
        array.Array->NullCount = 0;
        Assert.AreEqual(50L, array.Column(3, parentOffset: 2).Read<long>(1));
    }

    [TestMethod]
    public void DecimalReadTest()
    {
        var max = (BigInteger)decimal.MaxValue;
        using (var array = new NativeArrow("d:38,2", 2, null, NativeArrow.Decimals(16, 1234, -1234)))
        {
            Assert.AreEqual(12.34m, array.Column(2).Read<decimal>(0));
            Assert.AreEqual(-12.34m, array.Column(2).Read<decimal>(1));
            Assert.AreEqual(typeof(decimal), array.Column(2).ClrType);
        }
        // 96 bits fit System.Decimal, trailing zeros make room for more, and what is left does not fit
        using (var array = new NativeArrow("d:38,1", 5, null, NativeArrow.Decimals(16, max, -max, max * 10, max + 1, -(BigInteger.One << 127))))
        {
            var column = array.Column(5);
            Assert.AreEqual(decimal.MaxValue / 10, column.Read<decimal>(0));
            Assert.AreEqual(decimal.MinValue / 10, column.Read<decimal>(1));
            Assert.AreEqual(decimal.MaxValue, column.Read<decimal>(2));
            Assert.AreEqual("Argument 1 holds a Decimal with a scale of 1, which does not fit Decimal.",
                Assert.ThrowsExactly<OverflowException>(() => column.Read<decimal>(3)).Message);
            Assert.ThrowsExactly<OverflowException>(() => column.Read<decimal>(4));
        }
        // 256 bits, and a scale beyond System.Decimal's 28
        using (var array = new NativeArrow("d:76,30,256", 3, null, NativeArrow.Decimals(32, 15 * BigInteger.Pow(10, 29), -15 * BigInteger.Pow(10, 29), 1)))
        {
            var column = array.Column(3);
            Assert.AreEqual(1.5m, column.Read<decimal>(0));
            Assert.AreEqual(-1.5m, column.Read<decimal>(1));
            Assert.ThrowsExactly<OverflowException>(() => column.Read<decimal>(2));
        }
    }

    [TestMethod]
    public void StringReadTest()
    {
        // UTF-8 in int32 and int64 offsets, from the array's offset on
        foreach (var (format, large) in new[] { ("u", false), ("U", true) })
        {
            var (offsets, data) = NativeArrow.Strings(large, "x", "", "héllo", "😀");
            using var array = new NativeArrow(format, 4, null, offsets, data);
            array.Array->Offset = 1;
            var column = array.Column(3);
            CollectionAssert.AreEqual(new[] { "", "héllo", "😀" }, new[] { column.Read<string>(0), column.Read<string>(1), column.Read<string>(2) }, format);
            CollectionAssert.AreEqual(new byte[] { 0xF0, 0x9F, 0x98, 0x80 }, column.Read<byte[]>(2), format);
            Assert.AreEqual(typeof(string), column.ClrType, format);
        }
        // empty values only, which may come without a data buffer
        using (var array = new NativeArrow("u", 2, null, NativeArrow.Values(0, 0, 0), null))
        {
            Assert.AreEqual("", array.Column(2).Read<string>(1));
            Assert.AreEqual(0, array.Column(2).Read<byte[]>(0).Length);
        }
        // binary strings, which a string parameter takes only when they are valid UTF-8
        foreach (var (format, large) in new[] { ("z", false), ("Z", true) })
        {
            var (offsets, data) = NativeArrow.Strings(large, [0xFF, 0x00], "ok"u8.ToArray(), []);
            using var array = new NativeArrow(format, 3, null, offsets, data);
            var column = array.Column(3);
            CollectionAssert.AreEqual(new byte[] { 0xFF, 0x00 }, column.Read<byte[]>(0), format);
            Assert.AreEqual("Argument 1 is not valid UTF-8 in row 0: take it as byte[].",
                Assert.ThrowsExactly<InvalidOperationException>(() => column.Read<string>(0)).Message, format);
            Assert.AreEqual("ok", column.Read<string>(1), format);
            Assert.AreEqual("", column.Read<string>(2), format);
            Assert.AreEqual(typeof(byte[]), column.ClrType, format);
        }
        // fixed-size binary, padding included
        using (var array = new NativeArrow("w:3", 2, null, "ab\0xyz"u8.ToArray()))
        {
            var column = array.Column(2);
            Assert.AreEqual("ab\0", column.Read<string>(0));
            CollectionAssert.AreEqual("xyz"u8.ToArray(), (byte[])column.GetValue(1)!);
        }
        using (var array = new NativeArrow("l", 1, null, NativeArrow.Values(1L)))
        {
            Assert.AreEqual("Argument 1 (Int64) arrives as Arrow type 'l', which a scalar function cannot read as String.",
                Assert.ThrowsExactly<InvalidCastException>(() => array.Column(1, declaredType: "Int64").Read<string>(0)).Message);
        }
    }

    [TestMethod]
    public void DateTimeReadTest()
    {
        // every unit, before 1970 too, floored to the 100 ns of DateTime, as UTC whatever the time zone
        AssertDateTimes("tss:UTC", [0, -1, 1704164645], UnixEpoch, UnixEpoch.AddSeconds(-1), UnixEpoch.AddSeconds(1704164645));
        AssertDateTimes("tsm:Asia/Shanghai", [1704164645123, -1], UnixEpoch.AddTicks(17041646451230000), UnixEpoch.AddTicks(-10000));
        AssertDateTimes("tsu:", [1704164645123456, -1], UnixEpoch.AddTicks(17041646451234560), UnixEpoch.AddTicks(-10));
        AssertDateTimes("tsn:UTC", [1704164645123456789, -1, -100, -101],
            UnixEpoch.AddTicks(17041646451234567), UnixEpoch.AddTicks(-1), UnixEpoch.AddTicks(-1), UnixEpoch.AddTicks(-2));
        AssertDateTimes("tdm", [1709164800000], new DateTime(2024, 2, 29, 0, 0, 0, DateTimeKind.Utc));
        // days, as their midnight
        using (var array = new NativeArrow("tdD", 3, null, NativeArrow.Values(0, 19782, -25567)))
        {
            var column = array.Column(3);
            Assert.AreEqual(UnixEpoch, column.Read<DateTime>(0));
            Assert.AreEqual(new DateTime(2024, 2, 29), column.Read<DateTime>(1));
            Assert.AreEqual(new DateTime(1900, 1, 1), column.Read<DateTime?>(2));
            Assert.AreEqual(DateTimeKind.Utc, column.Read<DateTime>(2).Kind);
        }
        // what DateTime does not hold, beyond 9999 or overflowing the ticks
        using (var array = new NativeArrow("tsu:UTC", 2, null, NativeArrow.Values(253402300800000000L, long.MaxValue)))
        {
            var column = array.Column(2);
            StringAssert.Contains(Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => column.Read<DateTime>(0)).Message,
                "Argument 1 is outside the range of DateTime in row 0.");
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => column.Read<DateTime>(1));
            Assert.ThrowsExactly<InvalidCastException>(() => column.Read<long>(0));
        }
    }

    [TestMethod]
    public void UuidReadTest()
    {
        var uuid = Guid.Parse("123e4567-e89b-12d3-a456-426614174000");
        // the bytes in the order the UUID is written in, which the extension name marks as a UUID
        using (var array = new NativeArrow("w:16", 1, null, uuid.ToByteArray(bigEndian: true))
                   .WithMetadata(("PARQUET:logical_type", "UUID"), ("ARROW:extension:name", "arrow.uuid")))
        {
            var column = array.Column(1);
            Assert.AreEqual(uuid, column.Read<Guid>(0));
            Assert.AreEqual(typeof(Guid), column.ClrType);
            Assert.AreEqual(uuid, column.GetValue(0));
        }
        // without it they are bytes, which a Guid parameter still takes
        using (var array = new NativeArrow("w:16", 1, null, uuid.ToByteArray(bigEndian: true)))
        {
            var column = array.Column(1);
            Assert.AreEqual(uuid, column.Read<Guid?>(0));
            Assert.AreEqual(typeof(byte[]), column.ClrType);
        }
        using (var array = new NativeArrow("w:3", 1, null, "abc"u8.ToArray()))
            Assert.ThrowsExactly<InvalidCastException>(() => array.Column(1).Read<Guid>(0));
    }

    [TestMethod]
    public void UnsupportedArgumentTest()
    {
        // formats the binding does not read fail as the call starts, naming the declared type
        foreach (var format in new[] { "+l", "+m", "e", "tts", "tDs", "d:9,2,32", "w:0", "w:x", "ts" })
        {
            using var array = new NativeArrow(format, 1, null, NativeArrow.Values(0L));
            Assert.AreEqual($"Argument 1 (Array(Int64)) arrives as Arrow type '{format}', which a scalar function cannot read.",
                Assert.ThrowsExactly<NotSupportedException>(() => array.Column(1, declaredType: "Array(Int64)")).Message, format);
        }
        // and so do arrays that do not have the buffers of their format
        using (var array = new NativeArrow("l", 1, null, NativeArrow.Values(0L), NativeArrow.Values(0L)))
        {
            Assert.AreEqual("Argument 1 of Arrow type 'l' has 3 buffers.",
                Assert.ThrowsExactly<InvalidOperationException>(() => array.Column(1)).Message);
        }
        using (var array = new NativeArrow("u", 1, null, NativeArrow.Values(0, 0)))
            Assert.ThrowsExactly<InvalidOperationException>(() => array.Column(1));
        // as do CLR types the binding does not convert to
        using (var array = new NativeArrow("l", 1, null, NativeArrow.Values(0L)))
        {
            Assert.AreEqual("A scalar function cannot read an argument as System.TimeSpan.",
                Assert.ThrowsExactly<NotSupportedException>(() => array.Column(1).Read<TimeSpan>(0)).Message);
        }
    }

    [TestMethod]
    public void IntegerWriteTest()
    {
        // every integer type as its own width, taking any integer that fits it and refusing one that does not
        AssertIntegerResults<sbyte>("c", sbyte.MinValue, sbyte.MaxValue, value => (sbyte)value);
        AssertIntegerResults<short>("s", short.MinValue, short.MaxValue, value => (short)value);
        AssertIntegerResults<int>("i", int.MinValue, int.MaxValue, value => (int)value);
        AssertIntegerResults<long>("l", long.MinValue, long.MaxValue, value => (long)value);
        AssertIntegerResults<byte>("C", byte.MinValue, byte.MaxValue, value => (byte)value);
        AssertIntegerResults<ushort>("S", ushort.MinValue, ushort.MaxValue, value => (ushort)value);
        AssertIntegerResults<uint>("I", uint.MinValue, uint.MaxValue, value => (uint)value);
        AssertIntegerResults<ulong>("L", ulong.MinValue, ulong.MaxValue, value => (ulong)value);
    }

    [TestMethod]
    public void FloatingPointAndDateTimeWriteTest()
    {
        using (var result = Result<float>(3, column =>
               {
                   column.Write(0, 1.25);
                   column.Write(1, 3);
                   column.Write(2, ulong.MaxValue);
               }))
        {
            Assert.AreEqual("f", Format(result));
            CollectionAssert.AreEqual(new[] { 1.25f, 3f, 1.8446744E19f }, Values<float>(result, 1));
        }
        using (var result = Result<double>(2, column =>
               {
                   column.Write(0, 0.1f);
                   column.Write(1, long.MaxValue);
               }))
        {
            Assert.AreEqual("g", Format(result));
            CollectionAssert.AreEqual(new[] { (double)0.1f, 9.2233720368547758E18 }, Values<double>(result, 1));
        }
        // microseconds since 1970 in UTC, floored, from a DateTime of any kind
        var utc = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
        using (var result = Result<DateTime>(4, column =>
               {
                   column.Write(0, utc);
                   column.Write(1, DateTime.SpecifyKind(utc, DateTimeKind.Unspecified));
                   column.Write(2, utc.ToLocalTime());
                   column.Write(3, UnixEpoch.AddTicks(-1));
               }))
        {
            Assert.AreEqual("tsu:UTC", Format(result));
            CollectionAssert.AreEqual(new[] { 1704164645123456L, 1704164645123456L, 1704164645123456L, -1L }, Values<long>(result, 1));
        }
        // a value of another kind is refused, by name
        var column = ResultColumn.Factory(typeof(long))(1);
        try
        {
            Assert.AreEqual("A scalar function returning Int64 cannot write Double.",
                Assert.ThrowsExactly<InvalidCastException>(() => column.Write(0, 1.5)).Message);
            Assert.ThrowsExactly<InvalidCastException>(() => column.Write(0, utc));
            Assert.ThrowsExactly<InvalidCastException>(() => column.WriteValue(TimeSpan.Zero, 0));
        }
        finally
        {
            column.Close();
        }
    }

    [TestMethod]
    public void BooleanWriteTest()
    {
        // a bit per value, and a validity bit per row: unwritten rows are NULL, and a later write wins
        using var result = Result<bool>(10, column =>
        {
            column.Write(0, true);
            column.Write(1, false);
            column.WriteNull(2);
            column.Write(3, true);
            column.Write(5, true);
            column.Write(5, false);
            column.Write(9, (bool?)true);
            column.Write(8, (bool?)null);
        });
        Assert.AreEqual("b", Format(result));
        Assert.AreEqual(5L, result.Array->NullCount);
        CollectionAssert.AreEqual(NativeArrow.Bits(true, false, false, true, false, false, false, false, false, true), Bytes(result, 1, 2));
        CollectionAssert.AreEqual(NativeArrow.Bits(true, true, false, true, false, true, false, false, false, true), Bytes(result, 0, 2));
    }

    [TestMethod]
    public void StringWriteTest()
    {
        // UTF-8 laid out in int32 offsets, NULLs as empty values
        using (var result = Result<string>(4, column =>
               {
                   column.Write(0, "");
                   column.Write(1, "héllo");
                   column.WriteNull(2);
                   column.Write(3, "😀");
               }))
        {
            Assert.AreEqual("u", Format(result));
            Assert.AreEqual(3L, result.Array->BufferCount);
            Assert.AreEqual(1L, result.Array->NullCount);
            CollectionAssert.AreEqual(new[] { 0, 0, 6, 6, 10 }, Values<int>(result, 1, 5));
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("héllo😀"), Bytes(result, 2, 10));
        }
        // decimals and UUIDs as their text, which chDB parses into the declared type
        using (var result = Result<decimal>(2, column =>
               {
                   column.Write(0, 12.340m);
                   column.Write(1, (decimal?)-0.5m);
               }))
            Assert.AreEqual("12.340-0.5", Encoding.UTF8.GetString(Bytes(result, 2, 10)));
        using (var result = Result<Guid>(1, column => column.Write(0, Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"))))
            Assert.AreEqual("0f8fad5b-d9cb-469f-a165-70867728950e", Encoding.UTF8.GetString(Bytes(result, 2, 36)));
        // bytes as they were when written, even if the function fills the same array again
        var bytes = new byte[] { 1, 2, 3 };
        using (var result = Result<byte[]>(2, column =>
               {
                   column.Write(0, bytes);
                   bytes[0] = 9;
                   column.Write(1, "é");
               }))
        {
            Assert.AreEqual("z", Format(result));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0xC3, 0xA9 }, Bytes(result, 2, 5));
        }
        // no rows still has its buffers
        using (var result = Result<string>(0, _ => { }))
        {
            Assert.AreEqual(0L, result.Array->Length);
            CollectionAssert.AreEqual(new[] { 0 }, Values<int>(result, 1, 1));
            Assert.IsTrue(result.Array->Buffers[2] != null);
        }
        // and what does not fit the Arrow type is refused
        var text = ResultColumn.Factory(typeof(string))(1);
        var binary = ResultColumn.Factory(typeof(byte[]))(1);
        try
        {
            Assert.AreEqual("A scalar function returning String cannot write Byte[].",
                Assert.ThrowsExactly<InvalidCastException>(() => text.Write(0, new byte[] { 0xFF })).Message);
            Assert.AreEqual("A scalar function returning Byte[] cannot write Decimal.",
                Assert.ThrowsExactly<InvalidCastException>(() => binary.Write(0, 1m)).Message);
        }
        finally
        {
            text.Close();
            binary.Close();
        }
    }

    [TestMethod]
    public void ExportTest()
    {
        var unreleased = ResultColumn.Unreleased;
        var column = ResultColumn.Factory(typeof(long?))(3);
        column.Write(0, (long?)7);
        column.Write(1, (long?)null);
        using var result = new NativeArrow();
        column.Export(result.Schema, result.Array);
        // the export hands every buffer over: ending the call frees none of them, and takes no more writes
        column.Close();
        Assert.ThrowsExactly<ObjectDisposedException>(() => column.WriteValue(1L, 0));
        Assert.ThrowsExactly<ObjectDisposedException>(() => column.WriteNull(0));
        Assert.AreEqual(unreleased + 1, ResultColumn.Unreleased);
        Assert.AreEqual(3L, result.Array->Length);
        Assert.AreEqual(2L, result.Array->NullCount);
        Assert.AreEqual(0L, result.Array->Offset);
        Assert.AreEqual(2L, result.Array->BufferCount);
        Assert.AreEqual(0L, result.Array->ChildCount);
        CollectionAssert.AreEqual(NativeArrow.Bits(true, false, false), Bytes(result, 0, 1));
        Assert.AreEqual(7L, Values<long>(result, 1)[0]);
        Assert.AreEqual("", Marshal.PtrToStringAnsi((IntPtr)result.Schema->Name));
        Assert.AreEqual(2L, result.Schema->Flags); // ARROW_FLAG_NULLABLE
        Assert.AreEqual(0L, result.Schema->ChildCount);
        Assert.IsTrue(result.Schema->Metadata == null && result.Schema->Dictionary == null && result.Array->Dictionary == null);

        // chDB may move the structs before releasing them: what the release frees is all in the struct
        using var moved = new NativeArrow();
        *moved.Array = *result.Array;
        *moved.Schema = *result.Schema;
        result.Array->Release = IntPtr.Zero;
        result.Schema->Release = IntPtr.Zero;
        moved.Release();
        Assert.AreEqual(unreleased, ResultColumn.Unreleased);
        Assert.AreEqual(IntPtr.Zero, moved.Array->Release);
        Assert.AreEqual(IntPtr.Zero, moved.Schema->Release);

        // without a NULL there is no validity bitmap; rows are refused outside the batch
        var full = ResultColumn.Factory(typeof(long))(2);
        try
        {
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => full.WriteValue(1L, 2));
            Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => full.WriteNull(-1));
            full.WriteValue(1L, 0);
            full.WriteValue(2L, 1);
            using var exported = new NativeArrow();
            full.Export(exported.Schema, exported.Array);
            Assert.AreEqual(0L, exported.Array->NullCount);
            Assert.IsTrue(exported.Array->Buffers[0] == null);
        }
        finally
        {
            full.Close();
        }
        Assert.AreEqual(unreleased, ResultColumn.Unreleased);
    }

    private static void AssertOffsets<T>(params (string Field, int Offset)[] fields)
    {
        foreach (var (field, offset) in fields)
            Assert.AreEqual(offset, (int)Marshal.OffsetOf<T>(field), $"{typeof(T).Name}.{field}");
    }

    // each value of the column read as each integer type
    private static void AssertIntegers(string format, byte[] values)
    {
        var width = format.ToUpperInvariant() switch { "C" => 1, "S" => 2, "I" => 4, _ => 8 };
        var signed = char.IsLower(format[0]);
        var rows = values.Length / width;
        using var array = new NativeArrow(format, rows, null, values);
        var column = array.Column(rows);
        for (var row = 0; row < rows; row++)
        {
            var bytes = values.AsSpan(row * width, width).ToArray();
            var value = new BigInteger(bytes.Concat(new byte[] { signed && (bytes[width - 1] & 0x80) != 0 ? (byte)0xFF : (byte)0 }).ToArray());
            AssertInteger<sbyte>(column, row, value, sbyte.MinValue, sbyte.MaxValue, v => (sbyte)v);
            AssertInteger<short>(column, row, value, short.MinValue, short.MaxValue, v => (short)v);
            AssertInteger<int>(column, row, value, int.MinValue, int.MaxValue, v => (int)v);
            AssertInteger<long>(column, row, value, long.MinValue, long.MaxValue, v => (long)v);
            AssertInteger<byte>(column, row, value, byte.MinValue, byte.MaxValue, v => (byte)v);
            AssertInteger<ushort>(column, row, value, ushort.MinValue, ushort.MaxValue, v => (ushort)v);
            AssertInteger<uint>(column, row, value, uint.MinValue, uint.MaxValue, v => (uint)v);
            AssertInteger<ulong>(column, row, value, ulong.MinValue, ulong.MaxValue, v => (ulong)v);
        }
    }

    private static void AssertInteger<T>(ArrowColumn column, int row, BigInteger value, BigInteger min, BigInteger max, Func<BigInteger, T> convert)
    {
        if (value >= min && value <= max)
            Assert.AreEqual(convert(value), column.Read<T>(row), $"{value} as {typeof(T).Name}");
        else
            Assert.AreEqual($"Argument 1 holds {value}, which does not fit {typeof(T).Name}.",
                Assert.ThrowsExactly<OverflowException>(() => column.Read<T>(row)).Message);
    }

    private static void AssertDateTimes(string format, long[] values, params DateTime[] expected)
    {
        using var array = new NativeArrow(format, values.Length, null, NativeArrow.Values(values));
        var column = array.Column(values.Length);
        for (var row = 0; row < values.Length; row++)
        {
            Assert.AreEqual(expected[row], column.Read<DateTime>(row), $"{format} {values[row]}");
            Assert.AreEqual(DateTimeKind.Utc, column.Read<DateTime>(row).Kind, format);
        }
        Assert.AreEqual(typeof(DateTime), column.ClrType, format);
    }

    // the minimum and maximum of the type, written as the long or ulong that holds them, and one past each refused
    private static void AssertIntegerResults<T>(string format, BigInteger min, BigInteger max, Func<BigInteger, T> convert) where T : unmanaged
    {
        using (var result = Result<T>(2, column =>
               {
                   Write(column, 0, min);
                   Write(column, 1, max);
               }))
        {
            Assert.AreEqual(format, Format(result));
            CollectionAssert.AreEqual(new[] { convert(min), convert(max) }, Values<T>(result, 1), format);
        }
        var refused = ResultColumn.Factory(typeof(T))(1);
        try
        {
            foreach (var value in new[] { min - 1, max + 1 }.Where(value => value >= long.MinValue && value <= ulong.MaxValue))
            {
                Assert.AreEqual($"A scalar function returning {typeof(T).Name} cannot write {value}, which does not fit.",
                    Assert.ThrowsExactly<OverflowException>(() => Write(refused, 0, value)).Message, format);
            }
        }
        finally
        {
            refused.Close();
        }
    }

    private static void Write(ResultColumn column, int row, BigInteger value)
    {
        if (value >= long.MinValue && value <= long.MaxValue)
            column.Write(row, (long)value);
        else
            column.Write(row, (ulong)value);
    }

    // the result of a function returning T, exported as chDB takes it over
    private static NativeArrow Result<T>(int rows, Action<ResultColumn> write)
    {
        var column = ResultColumn.Factory(typeof(T))(rows);
        var result = new NativeArrow();
        try
        {
            write(column);
            column.Export(result.Schema, result.Array);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
        finally
        {
            column.Close();
        }
    }

    private static string Format(NativeArrow result) => Marshal.PtrToStringAnsi((IntPtr)result.Schema->Format)!;

    private static T[] Values<T>(NativeArrow result, int buffer, int? count = null) where T : unmanaged =>
        new ReadOnlySpan<T>(result.Array->Buffers[buffer], count ?? (int)result.Array->Length).ToArray();

    private static byte[] Bytes(NativeArrow result, int buffer, int count) => Values<byte>(result, buffer, count);
}
