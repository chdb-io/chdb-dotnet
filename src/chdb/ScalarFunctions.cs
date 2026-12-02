using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ChDb;

/// <summary>
/// chdb_scalar_function_options of chdb.h; struct_size tells the engine which fields it has.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeScalarFunctionOptions
{
    internal nuint StructSize;
    internal byte** ArgumentTypes;
    internal nuint ArgumentCount;
    internal byte* ReturnType;
    internal uint Flags;
    internal IntPtr Callback;
    internal IntPtr UserData;
    internal IntPtr Destroy;
}

/// <summary>
/// Registers scalar functions with chDB and runs them when it calls back.
/// chDB keeps the functions for the process: <c>user_data</c> is a GCHandle of the <see cref="Registration"/>,
/// which keeps the delegate alive until chDB destroys it after the drop. The engine calls a function on its own
/// threads, several at once, once per batch of rows.
/// </summary>
internal static unsafe class ScalarFunctions
{
    // chdb_scalar_function_flag
    private const uint VolatileFlag = 1u << 0;
    private const uint SpecialNullHandlingFlag = 1u << 1;
    private const uint BinaryStringsFlag = 1u << 2;

    // The ClickHouse type a parameter or result of each CLR type is declared as by default.
    private static readonly Dictionary<Type, string> ClickHouseTypes = new()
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

    private const string MissingAbi = "This libchdb lacks the scalar function ABI (needs v26.11.2-rc.3 or later).";

    // whether libchdb exports chdb_create_scalar_function and chdb_drop_scalar_function
    private static readonly Lazy<bool> HasAbi = new(() =>
    {
        try
        {
            Marshal.Prelink(NativeMethod(nameof(NativeMethods.chdb_create_scalar_function)));
            Marshal.Prelink(NativeMethod(nameof(NativeMethods.chdb_drop_scalar_function)));
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    });

    // Set while a function runs, on its thread and the tasks it starts: chDB waits for the function, so a call
    // into chDB from it would wait for itself.
    private static readonly AsyncLocal<bool> InFunction = new();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CallbackDelegate(IntPtr userData, ArrowSchema* argumentSchema, ArrowArray* arguments,
        ArrowSchema* resultSchema, ArrowArray* result, byte* error, nuint errorSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestroyDelegate(IntPtr userData);

    // static, so that the native entry points stay valid for as long as chDB may call them
    private static readonly CallbackDelegate CallbackInstance = Call;
    private static readonly DestroyDelegate DestroyInstance = Destroy;
    internal static readonly IntPtr CallbackPointer = Marshal.GetFunctionPointerForDelegate(CallbackInstance);
    private static readonly IntPtr DestroyPointer = Marshal.GetFunctionPointerForDelegate(DestroyInstance);

    // registrations chDB has not destroyed yet, for the tests
    internal static int Live;

    internal static void ThrowIfInFunction()
    {
        if (InFunction.Value)
            throw new InvalidOperationException(
                "A scalar function must not call into chDB: it runs inside a query, which waits for it.");
    }

    internal static void Register<TResult>(string name, ScalarFunctionOptions? options, Type[] parameterTypes,
        Action<ArrowColumn[], ResultColumn, int> body)
    {
        CheckName(name);
        var (argumentTypes, returnType, flags) = Declare(options, parameterTypes, typeof(TResult));
        var createResult = ResultColumn.Factory(typeof(TResult));

        RequireAbi();
        ThrowIfInFunction();
        var handle = GCHandle.Alloc(new Registration(argumentTypes, createResult, body));
        var handedOver = false;
        var strings = new IntPtr[argumentTypes.Length + 1];
        // counted first: another thread can drop the function, and chDB destroy it, as soon as it is registered
        Interlocked.Increment(ref Live);
        try
        {
            for (var i = 0; i < argumentTypes.Length; i++)
                strings[i] = Marshal.StringToCoTaskMemUTF8(argumentTypes[i]);
            strings[argumentTypes.Length] = Marshal.StringToCoTaskMemUTF8(returnType);
            fixed (IntPtr* types = strings)
            {
                var native = new NativeScalarFunctionOptions
                {
                    StructSize = (nuint)sizeof(NativeScalarFunctionOptions),
                    ArgumentTypes = argumentTypes.Length == 0 ? null : (byte**)types,
                    ArgumentCount = (nuint)argumentTypes.Length,
                    ReturnType = (byte*)strings[argumentTypes.Length],
                    Flags = flags,
                    Callback = CallbackPointer,
                    UserData = GCHandle.ToIntPtr(handle),
                    Destroy = DestroyPointer,
                };
                var result = LocalResult.FromHandle(Connection.CreateScalarFunction(name, &native));
                // A successful registration hands user_data over to chDB, a failed one leaves it here. Without a
                // result the outcome is unknown: better to keep the handle than to free what chDB may call.
                handedOver = result?.ErrorMessage is null;
                if (result is null)
                    throw new InvalidOperationException($"chDB returned no result for the registration of '{name}'.");
                if (result.ErrorMessage is not null)
                    throw new InvalidOperationException(result.ErrorMessage);
            }
        }
        finally
        {
            if (!handedOver)
            {
                Interlocked.Decrement(ref Live);
                handle.Free();
            }
            foreach (var s in strings)
                Marshal.FreeCoTaskMem(s);
        }
    }

    /// <summary>
    /// How a function of <paramref name="parameterTypes"/> returning <paramref name="resultType"/> is declared to chDB:
    /// the ClickHouse types of its arguments and result, and its chdb_scalar_function_flag bits.
    /// </summary>
    internal static (string[] ArgumentTypes, string ReturnType, uint Flags) Declare(ScalarFunctionOptions? options,
        Type[] parameterTypes, Type resultType)
    {
        foreach (var type in parameterTypes)
        {
            if (type != typeof(object) && !ClickHouseTypes.ContainsKey(Nullable.GetUnderlyingType(type) ?? type))
                throw new ArgumentException($"A scalar function cannot take a parameter of type {type}.", "function");
        }
        if (!ClickHouseTypes.ContainsKey(Nullable.GetUnderlyingType(resultType) ?? resultType))
            throw new ArgumentException($"A scalar function cannot return {resultType}.", "function");
        var argumentTypes = options?.ArgumentTypes?.ToArray() ?? Array.ConvertAll(parameterTypes, type => DefaultType(type, result: false));
        if (argumentTypes.Length != parameterTypes.Length)
            throw new ArgumentException($"{argumentTypes.Length} argument types for a function of {parameterTypes.Length} parameters.", nameof(options));
        foreach (var type in argumentTypes)
            CheckType(type);
        var returnType = options?.ReturnType ?? DefaultType(resultType, result: true);
        CheckType(returnType);

        var flags = 0u;
        if (!(options?.IsPureFunction ?? parameterTypes.Length > 0))
            flags |= VolatileFlag;
        if (options?.HandlesNulls ?? Array.Exists(parameterTypes, type => Nullable.GetUnderlyingType(type) is not null))
            flags |= SpecialNullHandlingFlag;
        if (options?.BinaryStrings ?? Array.Exists(parameterTypes, type => type == typeof(byte[])))
            flags |= BinaryStringsFlag;
        return (argumentTypes, returnType, flags);
    }

    internal static void Drop(string name)
    {
        CheckName(name);
        RequireAbi();
        ThrowIfInFunction();
        // the registrations outlive the connections, so the drop needs none
        var result = LocalResult.FromHandle(NativeMethods.chdb_drop_scalar_function(IntPtr.Zero, name))
            ?? throw new InvalidOperationException($"chDB returned no result for the drop of '{name}'.");
        if (result.ErrorMessage is not null)
            throw new InvalidOperationException(result.ErrorMessage);
    }

    private static int Call(IntPtr userData, ArrowSchema* argumentSchema, ArrowArray* arguments,
        ArrowSchema* resultSchema, ArrowArray* result, byte* error, nuint errorSize)
    {
        // nothing may unwind into chDB: an exception fails the query with its message
        try
        {
            InFunction.Value = true;
            try
            {
                ((Registration)GCHandle.FromIntPtr(userData).Target!).Run(argumentSchema, arguments, resultSchema, result);
            }
            finally
            {
                InFunction.Value = false;
            }
            return 0;
        }
        catch (Exception e)
        {
            WriteError(e, error, errorSize);
            return 1;
        }
    }

    // chDB calls it once, after the drop, when no query uses the function anymore, on any thread
    private static void Destroy(IntPtr userData)
    {
        try
        {
            GCHandle.FromIntPtr(userData).Free();
            Interlocked.Decrement(ref Live);
        }
        catch (InvalidOperationException)
        {
            // a handle freed already, which chDB never passes: still nothing may unwind into it
        }
    }

    // The exception as its ToString() starts, the type and message of it and its inner exceptions, without
    // the stack traces, truncated to the buffer at a character boundary.
    internal static void WriteError(Exception exception, byte* error, nuint errorSize)
    {
        if (error is null || errorSize == 0)
            return;
        var message = new StringBuilder();
        for (Exception? e = exception; e is not null; e = e.InnerException)
            message.Append(e == exception ? "" : " ---> ").Append(e.GetType().FullName).Append(": ").Append(e.Message);
        var bytes = Encoding.UTF8.GetBytes(message.ToString());
        var length = (int)Math.Min((ulong)bytes.Length, (ulong)errorSize - 1);
        while (length > 0 && length < bytes.Length && (bytes[length] & 0xC0) == 0x80)
            length--;
        Marshal.Copy(bytes, 0, (IntPtr)error, length);
        error[length] = 0;
    }

    private static string DefaultType(Type type, bool result)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (!ClickHouseTypes.TryGetValue(underlying ?? type, out var name))
            throw new ArgumentException($"{type} has no default ClickHouse type: give it in ScalarFunctionOptions.", "options");
        return result && underlying is not null ? $"Nullable({name})" : name;
    }

    private static void CheckName(string name)
    {
        if (name is null)
            throw new ArgumentNullException(nameof(name));
        if (name.Length == 0 || name.IndexOf('\0') >= 0)
            throw new ArgumentException("A scalar function needs a name without NUL characters.", nameof(name));
    }

    private static void CheckType(string type)
    {
        if (string.IsNullOrEmpty(type) || type.IndexOf('\0') >= 0)
            throw new ArgumentException($"'{type}' is not a ClickHouse type.", "options");
    }

    private static void RequireAbi()
    {
        if (!HasAbi.Value)
            throw new NotSupportedException(MissingAbi);
    }

    private static MethodInfo NativeMethod(string name) =>
        typeof(NativeMethods).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// A registered function: what chDB's <c>user_data</c> refers to.
    /// </summary>
    internal sealed class Registration
    {
        private readonly string[] _argumentTypes;
        private readonly Func<int, ResultColumn> _createResult;
        private readonly Action<ArrowColumn[], ResultColumn, int> _body;

        internal Registration(string[] argumentTypes, Func<int, ResultColumn> createResult, Action<ArrowColumn[], ResultColumn, int> body)
        {
            _argumentTypes = argumentTypes;
            _createResult = createResult;
            _body = body;
        }

        // Computes a batch. The arguments stay chDB's, which releases them after the call; the result is built
        // in native memory, which the exported array hands over to chDB.
        internal void Run(ArrowSchema* argumentSchema, ArrowArray* arguments, ArrowSchema* resultSchema, ArrowArray* result)
        {
            if (argumentSchema->ChildCount != _argumentTypes.Length || arguments->ChildCount != _argumentTypes.Length)
                throw new InvalidOperationException($"chDB passed {arguments->ChildCount} arguments to a function of {_argumentTypes.Length}.");
            var rows = checked((int)arguments->Length);
            var columns = new ArrowColumn[_argumentTypes.Length];
            ResultColumn? output = null;
            try
            {
                for (var i = 0; i < columns.Length; i++)
                    columns[i] = new ArrowColumn(i + 1, _argumentTypes[i], argumentSchema->Children[i], arguments->Children[i], arguments->Offset, rows);
                output = _createResult(rows);
                _body(columns, output, rows);
                output.Export(resultSchema, result);
            }
            finally
            {
                foreach (var column in columns)
                    column?.Close();
                output?.Close();
            }
        }
    }
}
