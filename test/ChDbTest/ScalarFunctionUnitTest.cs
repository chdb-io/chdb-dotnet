using System.Runtime.InteropServices;
using System.Text;

namespace ChDb;

// How a function is declared to chDB, without the engine: the ClickHouse types and flags its CLR types and options give.
[TestClass]
public unsafe class ScalarFunctionDeclarationTest
{
    // chdb_scalar_function_flag of chdb.h
    private const uint Volatile = 1, SpecialNullHandling = 2, BinaryStrings = 4;

    [TestMethod]
    public void DefaultTypeTest()
    {
        var types = new Dictionary<Type, string>
        {
            [typeof(bool)] = "Bool",
            [typeof(sbyte)] = "Int8",
            [typeof(short)] = "Int16",
            [typeof(int)] = "Int32",
            [typeof(long)] = "Int64",
            [typeof(byte)] = "UInt8",
            [typeof(ushort)] = "UInt16",
            [typeof(uint)] = "UInt32",
            [typeof(ulong)] = "UInt64",
            [typeof(float)] = "Float32",
            [typeof(double)] = "Float64",
            [typeof(decimal)] = "Decimal(38, 18)",
            [typeof(string)] = "String",
            [typeof(byte[])] = "String",
            [typeof(DateTime)] = "DateTime64(6)",
            [typeof(Guid)] = "UUID",
        };
        foreach (var (type, clickHouseType) in types)
        {
            var declaration = ScalarFunctions.Declare(null, [type], type);
            CollectionAssert.AreEqual(new[] { clickHouseType }, declaration.ArgumentTypes, type.Name);
            Assert.AreEqual(clickHouseType, declaration.ReturnType, type.Name);
            if (!type.IsValueType)
                continue;
            // a nullable value type is the same argument, chDB stripping Nullable from those, and a Nullable result
            var nullable = typeof(Nullable<>).MakeGenericType(type);
            declaration = ScalarFunctions.Declare(null, [nullable], nullable);
            CollectionAssert.AreEqual(new[] { clickHouseType }, declaration.ArgumentTypes, nullable.Name);
            Assert.AreEqual($"Nullable({clickHouseType})", declaration.ReturnType, type.Name);
        }
        Assert.AreEqual(0, ScalarFunctions.Declare(null, [], typeof(long)).ArgumentTypes.Length);
    }

    [TestMethod]
    public void DefaultFlagsTest()
    {
        // as in DuckDB.NET, a function without parameters is not pure, and a nullable value type parameter makes it
        // handle NULLs; a byte[] parameter takes binary strings
        Assert.AreEqual(Volatile, Flags(null, []));
        Assert.AreEqual(0u, Flags(null, typeof(long), typeof(string)));
        Assert.AreEqual(SpecialNullHandling, Flags(null, typeof(long), typeof(DateTime?)));
        Assert.AreEqual(BinaryStrings, Flags(null, typeof(string), typeof(byte[])));
        Assert.AreEqual(SpecialNullHandling | BinaryStrings, Flags(null, typeof(byte[]), typeof(int?)));
    }

    [TestMethod]
    public void ExplicitOptionsTest()
    {
        // an option given overrides what the types imply, either way
        Assert.AreEqual(0u, Flags(new ScalarFunctionOptions { IsPureFunction = true }));
        Assert.AreEqual(Volatile, Flags(new ScalarFunctionOptions { IsPureFunction = false }, typeof(long)));
        Assert.AreEqual(0u, Flags(new ScalarFunctionOptions { HandlesNulls = false }, typeof(long?)));
        Assert.AreEqual(SpecialNullHandling, Flags(new ScalarFunctionOptions { HandlesNulls = true }, typeof(long)));
        Assert.AreEqual(0u, Flags(new ScalarFunctionOptions { BinaryStrings = false }, typeof(byte[])));
        Assert.AreEqual(BinaryStrings, Flags(new ScalarFunctionOptions { BinaryStrings = true }, typeof(string)));
        Assert.AreEqual(Volatile | SpecialNullHandling | BinaryStrings,
            Flags(new ScalarFunctionOptions { IsPureFunction = false, HandlesNulls = true, BinaryStrings = true }, typeof(long)));
        Assert.AreEqual(0u, Flags(new ScalarFunctionOptions { IsPureFunction = true, HandlesNulls = false, BinaryStrings = false }, typeof(int?), typeof(byte[])));

        // ClickHouse types go to chDB as they are, which then checks them, for an object parameter too; the
        // declaration keeps its own copy of them
        var argumentTypes = new List<string> { "LowCardinality(Nullable(String))", "Array(Int64)" };
        var declaration = ScalarFunctions.Declare(new ScalarFunctionOptions { ArgumentTypes = argumentTypes, ReturnType = "Nullable(Decimal(9, 2))" },
            [typeof(string), typeof(object)], typeof(decimal));
        argumentTypes[0] = "Int8";
        CollectionAssert.AreEqual(new[] { "LowCardinality(Nullable(String))", "Array(Int64)" }, declaration.ArgumentTypes);
        Assert.AreEqual("Nullable(Decimal(9, 2))", declaration.ReturnType);
    }

    [TestMethod]
    public void RejectedDeclarationTest()
    {
        // CLR types the binding has no Arrow conversion for, as parameters and as results
        foreach (var type in new[] { typeof(char), typeof(DateTimeOffset), typeof(TimeSpan?), typeof(int[]), typeof(List<int>), typeof(IntPtr) })
        {
            Assert.AreEqual($"A scalar function cannot take a parameter of type {type}. (Parameter 'function')",
                Assert.ThrowsExactly<ArgumentException>(() => ScalarFunctions.Declare(null, [typeof(long), type], typeof(long))).Message);
            Assert.AreEqual($"A scalar function cannot return {type}. (Parameter 'function')",
                Assert.ThrowsExactly<ArgumentException>(() => ScalarFunctions.Declare(null, [typeof(long)], type)).Message);
        }
        Assert.ThrowsExactly<ArgumentException>(() => ScalarFunctions.Declare(null, [], typeof(object)));
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() => ScalarFunctions.Declare(null, [typeof(object)], typeof(long))).Message,
            "System.Object has no default ClickHouse type: give it in ScalarFunctionOptions.");

        // as many ClickHouse types as parameters
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() =>
            ScalarFunctions.Declare(new ScalarFunctionOptions { ArgumentTypes = ["Int64"] }, [], typeof(long))).Message,
            "1 argument types for a function of 0 parameters.");
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() =>
            ScalarFunctions.Declare(new ScalarFunctionOptions { ArgumentTypes = [] }, [typeof(long)], typeof(long))).Message,
            "0 argument types for a function of 1 parameters.");

        // and none that is empty or that a C string cannot carry
        foreach (var type in new[] { null, "", "Int\0" })
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                ScalarFunctions.Declare(new ScalarFunctionOptions { ArgumentTypes = [type!] }, [typeof(long)], typeof(long)));
        }
        StringAssert.Contains(Assert.ThrowsExactly<ArgumentException>(() =>
            ScalarFunctions.Declare(new ScalarFunctionOptions { ReturnType = "" }, [typeof(long)], typeof(long))).Message, "'' is not a ClickHouse type.");
    }

    [TestMethod]
    public void NativeOptionsLayoutTest()
    {
        // chdb_scalar_function_options on the 64-bit platforms libchdb is built for, struct_size telling its version
        Assert.AreEqual(64, sizeof(NativeScalarFunctionOptions));
        var fields = new[]
        {
            (nameof(NativeScalarFunctionOptions.StructSize), 0), (nameof(NativeScalarFunctionOptions.ArgumentTypes), 8),
            (nameof(NativeScalarFunctionOptions.ArgumentCount), 16), (nameof(NativeScalarFunctionOptions.ReturnType), 24),
            (nameof(NativeScalarFunctionOptions.Flags), 32), (nameof(NativeScalarFunctionOptions.Callback), 40),
            (nameof(NativeScalarFunctionOptions.UserData), 48), (nameof(NativeScalarFunctionOptions.Destroy), 56),
        };
        foreach (var (field, offset) in fields)
            Assert.AreEqual(offset, (int)Marshal.OffsetOf<NativeScalarFunctionOptions>(field), field);
    }

    private static uint Flags(ScalarFunctionOptions? options, params Type[] parameterTypes) =>
        ScalarFunctions.Declare(options, parameterTypes, typeof(long)).Flags;
}

// The callback that chDB calls, called here through the same native entry point, with arguments built as chDB builds
// them: what it hands back, what it reports, and the guard against calls into chDB while it runs.
[TestClass]
public unsafe class ScalarFunctionCallbackTest
{
    private const int ErrorSize = 256;

    [TestMethod]
    public void CallTest()
    {
        var (inFunction, inTask) = (false, false);
        var registration = new ScalarFunctions.Registration(["Int64"], ResultColumn.Factory(typeof(long)), (arguments, result, rows) =>
        {
            inFunction = Refused(ScalarFunctions.ThrowIfInFunction);
            inTask = Task.Run(() => Refused(ScalarFunctions.ThrowIfInFunction)).Result;
            for (var row = 0; row < rows; row++)
                result.Write(row, arguments[0].Read<long>(row) * 2);
        });
        // the struct's offset applies to its children
        using var arguments = NativeArrow.Struct(2, new NativeArrow("l", 3, null, NativeArrow.Values(1L, 2L, 3L)));
        arguments.Array->Offset = 1;
        using var result = new NativeArrow();
        var error = stackalloc byte[ErrorSize];
        var unreleased = ResultColumn.Unreleased;

        Assert.AreEqual(0, Call(registration, arguments, result, error));
        Assert.AreEqual(0, error[0]);
        Assert.AreEqual(2L, result.Array->Length);
        CollectionAssert.AreEqual(new[] { 4L, 6L }, new ReadOnlySpan<long>(result.Array->Buffers[1], 2).ToArray());
        Assert.AreEqual(unreleased + 1, ResultColumn.Unreleased);
        result.Release();
        Assert.AreEqual(unreleased, ResultColumn.Unreleased);

        // the guard holds while the function runs, in the tasks it starts as well, and not after
        Assert.IsTrue(inFunction);
        Assert.IsTrue(inTask);
        Assert.IsFalse(Refused(ScalarFunctions.ThrowIfInFunction));
    }

    [TestMethod]
    public void FailedCallTest()
    {
        var registration = new ScalarFunctions.Registration(["Int64"], ResultColumn.Factory(typeof(string)), (arguments, result, rows) =>
        {
            result.Write(0, "written before the failure");
            throw new InvalidOperationException("outer", new FormatException("inner"));
        });
        using var arguments = NativeArrow.Struct(1, new NativeArrow("l", 1, null, NativeArrow.Values(1L)));
        using var result = new NativeArrow();
        var error = stackalloc byte[ErrorSize];
        var unreleased = ResultColumn.Unreleased;

        // the query fails with the message, and the result is left as chDB passed it, with nothing to release
        Assert.AreEqual(1, Call(registration, arguments, result, error));
        Assert.AreEqual("System.InvalidOperationException: outer ---> System.FormatException: inner", Marshal.PtrToStringUTF8((IntPtr)error));
        Assert.AreEqual(IntPtr.Zero, result.Array->Release);
        Assert.AreEqual(IntPtr.Zero, result.Schema->Release);
        Assert.AreEqual(unreleased, ResultColumn.Unreleased);
        Assert.IsFalse(Refused(ScalarFunctions.ThrowIfInFunction));

        // as it does for arguments that are not the declared ones
        using var two = NativeArrow.Struct(1, new NativeArrow("l", 1, null, NativeArrow.Values(1L)), new NativeArrow("l", 1, null, NativeArrow.Values(2L)));
        Assert.AreEqual(1, Call(registration, two, result, error));
        Assert.AreEqual("System.InvalidOperationException: chDB passed 2 arguments to a function of 1.", Marshal.PtrToStringUTF8((IntPtr)error));
        Assert.AreEqual(IntPtr.Zero, result.Array->Release);
    }

    [TestMethod]
    public void ErrorMessageTest()
    {
        var error = stackalloc byte[ErrorSize];
        // the type and message of the exception and its inner ones, as ToString() starts
        var nested = new ArgumentException("outer", new AggregateException("middle", new FormatException("inner")));
        ScalarFunctions.WriteError(nested, error, ErrorSize);
        Assert.AreEqual("System.ArgumentException: outer ---> System.AggregateException: middle (inner) ---> System.FormatException: inner",
            Marshal.PtrToStringUTF8((IntPtr)error));

        // cut to the buffer, NUL included, before a character that does not fit whole: "é" is 2 bytes, "😀" is 4
        var prefix = "System.Exception: ";
        foreach (var (text, size, expected) in new[]
                 {
                     ("é", 20, prefix), ("é", 21, prefix + "é"),
                     ("😀", 19, prefix), ("😀", 22, prefix), ("😀", 23, prefix + "😀"),
                     ("a😀", 20, prefix + "a"), ("a😀", 24, prefix + "a😀"),
                 })
        {
            new Span<byte>(error, ErrorSize).Fill(0xAA);
            ScalarFunctions.WriteError(new Exception(text), error, (nuint)size);
            var length = Encoding.UTF8.GetByteCount(expected);
            Assert.AreEqual(expected, Encoding.UTF8.GetString(error, length), $"{text} in {size} bytes");
            Assert.AreEqual(0, error[length], $"{text} in {size} bytes");
            Assert.AreEqual(0xAA, error[size], "past the buffer");
        }

        // a buffer of one byte takes the NUL only, and none is not written
        error[0] = 0xAA;
        ScalarFunctions.WriteError(new Exception("message"), error, 1);
        Assert.AreEqual(0, error[0]);
        error[0] = 0xAA;
        ScalarFunctions.WriteError(new Exception("message"), error, 0);
        Assert.AreEqual(0xAA, error[0]);
        ScalarFunctions.WriteError(new Exception("message"), null, ErrorSize);
    }

    // calls the registered function as chDB does, through its native entry point and user_data
    private static int Call(ScalarFunctions.Registration registration, NativeArrow arguments, NativeArrow result, byte* error)
    {
        var handle = GCHandle.Alloc(registration);
        try
        {
            var callback = (delegate* unmanaged[Cdecl]<IntPtr, ArrowSchema*, ArrowArray*, ArrowSchema*, ArrowArray*, byte*, nuint, int>)(void*)ScalarFunctions.CallbackPointer;
            new Span<byte>(error, ErrorSize).Clear();
            return callback(GCHandle.ToIntPtr(handle), arguments.Schema, arguments.Array, result.Schema, result.Array, error, ErrorSize);
        }
        finally
        {
            handle.Free();
        }
    }

    // whether the action refuses to call into chDB
    private static bool Refused(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
