using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ChDb;

// The structs of the Arrow C data interface (arrow/c/abi.h) that scalar functions exchange with chDB.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ArrowSchema
{
    internal byte* Format;
    internal byte* Name;
    internal byte* Metadata;
    internal long Flags;
    internal long ChildCount;
    internal ArrowSchema** Children;
    internal ArrowSchema* Dictionary;
    internal IntPtr Release;
    internal void* PrivateData;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ArrowArray
{
    internal long Length;
    internal long NullCount;
    internal long Offset;
    internal long BufferCount;
    internal long ChildCount;
    internal void** Buffers;
    internal ArrowArray** Children;
    internal ArrowArray* Dictionary;
    internal IntPtr Release;
    internal void* PrivateData;
}

// The Arrow types that scalar functions read their arguments from and write their results as.
internal enum ArrowType
{
    Boolean,
    Int8,
    Int16,
    Int32,
    Int64,
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    Float32,
    Float64,
    Utf8,
    LargeUtf8,
    Binary,
    LargeBinary,
    FixedSizeBinary,
    Uuid,
    Date32,
    Date64,
    Timestamp,
    Decimal,
}

/// <summary>
/// One argument of a batch, read in place from chDB's Arrow array, which chDB releases after the call: the
/// values are copied out, and the column refuses to be read once the call is over.
/// </summary>
internal sealed unsafe class ArrowColumn : IScalarFunctionReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1).Ticks;

    private readonly int _argument; // 1-based, for the messages
    private readonly string _declaredType; // for the messages too
    private readonly string _format;
    private readonly ArrowType _type;
    private readonly int _width; // bytes of a FixedSizeBinary, Uuid or Decimal value
    private readonly int _scale; // of a Decimal
    private readonly char _unit; // of a Timestamp: s, m(illi), u(micro) or n(ano)seconds
    private readonly long _offset;
    private readonly int _rows;
    private readonly byte* _validity; // null without NULLs
    private readonly byte* _values;
    private readonly byte* _data; // of the variable-width types
    private bool _closed;

    internal ArrowColumn(int argument, string declaredType, ArrowSchema* schema, ArrowArray* array, long parentOffset, int rows)
    {
        _argument = argument;
        _declaredType = declaredType;
        _format = Marshal.PtrToStringAnsi((IntPtr)schema->Format) ?? "";
        _type = Parse(_format, schema->Metadata, out _width, out _scale, out _unit);
        var variableWidth = _type is ArrowType.Utf8 or ArrowType.LargeUtf8 or ArrowType.Binary or ArrowType.LargeBinary;
        if (array->BufferCount != (variableWidth ? 3 : 2))
            throw new InvalidOperationException($"Argument {argument} of Arrow type '{_format}' has {array->BufferCount} buffers.");
        // a struct array's offset applies to its children as well
        _offset = parentOffset + array->Offset;
        _rows = rows;
        _validity = array->NullCount == 0 ? null : (byte*)array->Buffers[0];
        _values = (byte*)array->Buffers[1];
        _data = variableWidth ? (byte*)array->Buffers[2] : null;
    }

    public Type ClrType => _type switch
    {
        ArrowType.Boolean => typeof(bool),
        ArrowType.Int8 => typeof(sbyte),
        ArrowType.Int16 => typeof(short),
        ArrowType.Int32 => typeof(int),
        ArrowType.Int64 => typeof(long),
        ArrowType.UInt8 => typeof(byte),
        ArrowType.UInt16 => typeof(ushort),
        ArrowType.UInt32 => typeof(uint),
        ArrowType.UInt64 => typeof(ulong),
        ArrowType.Float32 => typeof(float),
        ArrowType.Float64 => typeof(double),
        ArrowType.Utf8 or ArrowType.LargeUtf8 => typeof(string),
        ArrowType.Binary or ArrowType.LargeBinary or ArrowType.FixedSizeBinary => typeof(byte[]),
        ArrowType.Uuid => typeof(Guid),
        ArrowType.Date32 or ArrowType.Date64 or ArrowType.Timestamp => typeof(DateTime),
        _ => typeof(decimal),
    };

    public bool IsValid(int row)
    {
        CheckRow(row);
        return !IsNull(row);
    }

    public T GetValue<T>(int row)
    {
        CheckRow(row);
        if (IsNull(row) && default(T) is not null)
            throw new InvalidOperationException($"Argument {_argument} is NULL in row {row}, which {typeof(T).Name} cannot hold.");
        return Read<T>(row);
    }

    public object? GetValue(int row)
    {
        CheckRow(row);
        return IsNull(row) ? null : Get<object>(row);
    }

    internal void Close() => _closed = true;

    /// <summary>
    /// The value of a row as a parameter of type <typeparamref name="T"/> takes it: a NULL as <c>null</c> if
    /// <typeparamref name="T"/> can hold one.
    /// </summary>
    internal T Read<T>(int row)
    {
        if (!IsNull(row))
            return Get<T>(row);
        if (default(T) is null)
            return default!;
        throw new InvalidOperationException(
            $"Argument {_argument} is NULL, which a parameter of type {typeof(T).Name} cannot take: make it {typeof(T).Name}? to take NULLs.");
    }

    private bool IsNull(int row)
    {
        var i = _offset + row;
        return _validity is not null && (_validity[i >> 3] & (1 << (int)(i & 7))) == 0;
    }

    private void CheckRow(int row)
    {
        if (_closed)
            throw new ObjectDisposedException(nameof(IScalarFunctionReader), "The arguments of a scalar function are valid during its call only.");
        if ((uint)row >= (uint)_rows)
            throw new ArgumentOutOfRangeException(nameof(row), row, $"The batch has {_rows} rows.");
    }

    // The value of a row that is not NULL. Integers convert to any integer type that holds the value, and to
    // the floating-point and decimal types; the other types convert as the type tests below say.
    private T Get<T>(int row)
    {
        // typeof(T) is a constant for the JIT, which keeps a single test of the chain for a value type, and the
        // casts through object box nothing then; a nullable value type reads as the type under it
        if (typeof(T) == typeof(long?)) return AsNullable<long, T>(Get<long>(row));
        if (typeof(T) == typeof(int?)) return AsNullable<int, T>(Get<int>(row));
        if (typeof(T) == typeof(short?)) return AsNullable<short, T>(Get<short>(row));
        if (typeof(T) == typeof(sbyte?)) return AsNullable<sbyte, T>(Get<sbyte>(row));
        if (typeof(T) == typeof(ulong?)) return AsNullable<ulong, T>(Get<ulong>(row));
        if (typeof(T) == typeof(uint?)) return AsNullable<uint, T>(Get<uint>(row));
        if (typeof(T) == typeof(ushort?)) return AsNullable<ushort, T>(Get<ushort>(row));
        if (typeof(T) == typeof(byte?)) return AsNullable<byte, T>(Get<byte>(row));
        if (typeof(T) == typeof(double?)) return AsNullable<double, T>(Get<double>(row));
        if (typeof(T) == typeof(float?)) return AsNullable<float, T>(Get<float>(row));
        if (typeof(T) == typeof(bool?)) return AsNullable<bool, T>(Get<bool>(row));
        if (typeof(T) == typeof(decimal?)) return AsNullable<decimal, T>(Get<decimal>(row));
        if (typeof(T) == typeof(DateTime?)) return AsNullable<DateTime, T>(Get<DateTime>(row));
        if (typeof(T) == typeof(Guid?)) return AsNullable<Guid, T>(Get<Guid>(row));

        if (typeof(T) == typeof(long))
            return (T)(object)GetSigned(row, typeof(long), long.MinValue, long.MaxValue);
        if (typeof(T) == typeof(int))
            return (T)(object)(int)GetSigned(row, typeof(int), int.MinValue, int.MaxValue);
        if (typeof(T) == typeof(short))
            return (T)(object)(short)GetSigned(row, typeof(short), short.MinValue, short.MaxValue);
        if (typeof(T) == typeof(sbyte))
            return (T)(object)(sbyte)GetSigned(row, typeof(sbyte), sbyte.MinValue, sbyte.MaxValue);
        if (typeof(T) == typeof(ulong))
            return (T)(object)GetUnsigned(row, typeof(ulong), ulong.MaxValue);
        if (typeof(T) == typeof(uint))
            return (T)(object)(uint)GetUnsigned(row, typeof(uint), uint.MaxValue);
        if (typeof(T) == typeof(ushort))
            return (T)(object)(ushort)GetUnsigned(row, typeof(ushort), ushort.MaxValue);
        if (typeof(T) == typeof(byte))
            return (T)(object)(byte)GetUnsigned(row, typeof(byte), byte.MaxValue);
        if (typeof(T) == typeof(double))
            return (T)(object)GetDouble(row, typeof(double));
        if (typeof(T) == typeof(float))
            return (T)(object)(_type == ArrowType.Float32 ? ((float*)_values)[_offset + row] : (float)GetDouble(row, typeof(float)));
        if (typeof(T) == typeof(bool))
            return (T)(object)GetBoolean(row);
        if (typeof(T) == typeof(decimal))
            return (T)(object)GetDecimal(row);
        if (typeof(T) == typeof(DateTime))
            return (T)(object)GetDateTime(row);
        if (typeof(T) == typeof(Guid))
            return (T)(object)GetGuid(row);
        if (typeof(T) == typeof(string))
            return (T)(object)GetString(row);
        if (typeof(T) == typeof(byte[]))
            return (T)(object)GetBytes(row);
        if (typeof(T) == typeof(object))
            return (T)GetNatural(row);
        throw new NotSupportedException($"A scalar function cannot read an argument as {typeof(T)}.");
    }

    // A value as T, which is V?: through a reference to it, as a cast through object would box it.
    private static T AsNullable<V, T>(V value) where V : struct
    {
        V? nullable = value;
        return __refvalue(__makeref(nullable), T);
    }

    private object GetNatural(int row) => _type switch
    {
        ArrowType.Boolean => GetBoolean(row),
        ArrowType.Int8 => Get<sbyte>(row),
        ArrowType.Int16 => Get<short>(row),
        ArrowType.Int32 => Get<int>(row),
        ArrowType.Int64 => Get<long>(row),
        ArrowType.UInt8 => Get<byte>(row),
        ArrowType.UInt16 => Get<ushort>(row),
        ArrowType.UInt32 => Get<uint>(row),
        ArrowType.UInt64 => Get<ulong>(row),
        ArrowType.Float32 => Get<float>(row),
        ArrowType.Float64 => Get<double>(row),
        ArrowType.Utf8 or ArrowType.LargeUtf8 => GetString(row),
        ArrowType.Binary or ArrowType.LargeBinary or ArrowType.FixedSizeBinary => GetBytes(row),
        ArrowType.Uuid => GetGuid(row),
        ArrowType.Date32 or ArrowType.Date64 or ArrowType.Timestamp => GetDateTime(row),
        _ => GetDecimal(row),
    };

    private bool IsSigned => _type is ArrowType.Int8 or ArrowType.Int16 or ArrowType.Int32 or ArrowType.Int64;

    private bool IsUnsigned => _type is ArrowType.UInt8 or ArrowType.UInt16 or ArrowType.UInt32 or ArrowType.UInt64;

    private long ReadSigned(long i) => _type switch
    {
        ArrowType.Int8 => ((sbyte*)_values)[i],
        ArrowType.Int16 => ((short*)_values)[i],
        ArrowType.Int32 => ((int*)_values)[i],
        _ => ((long*)_values)[i],
    };

    private ulong ReadUnsigned(long i) => _type switch
    {
        ArrowType.UInt8 => _values[i],
        ArrowType.UInt16 => ((ushort*)_values)[i],
        ArrowType.UInt32 => ((uint*)_values)[i],
        _ => ((ulong*)_values)[i],
    };

    private long GetSigned(int row, Type target, long min, long max)
    {
        var i = _offset + row;
        if (IsSigned)
        {
            var value = ReadSigned(i);
            return value >= min && value <= max ? value : throw DoesNotFit(value, target);
        }
        if (IsUnsigned)
        {
            var value = ReadUnsigned(i);
            return value <= (ulong)max ? (long)value : throw DoesNotFit(value, target);
        }
        throw CannotRead(target);
    }

    private ulong GetUnsigned(int row, Type target, ulong max)
    {
        var i = _offset + row;
        if (IsUnsigned)
        {
            var value = ReadUnsigned(i);
            return value <= max ? value : throw DoesNotFit(value, target);
        }
        if (IsSigned)
        {
            var value = ReadSigned(i);
            return value >= 0 && (ulong)value <= max ? (ulong)value : throw DoesNotFit(value, target);
        }
        throw CannotRead(target);
    }

    private double GetDouble(int row, Type target)
    {
        var i = _offset + row;
        return _type switch
        {
            ArrowType.Float64 => ((double*)_values)[i],
            ArrowType.Float32 => ((float*)_values)[i],
            _ when IsSigned => ReadSigned(i),
            _ when IsUnsigned => ReadUnsigned(i),
            _ => throw CannotRead(target),
        };
    }

    private bool GetBoolean(int row)
    {
        if (_type != ArrowType.Boolean)
            throw CannotRead(typeof(bool));
        var i = _offset + row;
        return (_values[i >> 3] & (1 << (int)(i & 7))) != 0;
    }

    private decimal GetDecimal(int row)
    {
        var i = _offset + row;
        if (IsSigned)
            return ReadSigned(i);
        if (IsUnsigned)
            return ReadUnsigned(i);
        if (_type != ArrowType.Decimal)
            throw CannotRead(typeof(decimal));
        // a little-endian two's complement integer of 128 or 256 bits, scaled by 10^-scale
        var p = _values + i * _width;
        if (_width == 16 && _scale <= 28)
        {
            var (low, high) = (((ulong*)p)[0], ((long*)p)[1]);
            var negative = high < 0;
            if (negative)
            {
                low = ~low + 1;
                high = ~high + (low == 0 ? 1 : 0);
            }
            if ((ulong)high <= uint.MaxValue)
                return new decimal((int)low, (int)(low >> 32), (int)high, negative, (byte)_scale);
        }
        var value = new BigInteger(new ReadOnlySpan<byte>(p, _width));
        var scale = _scale;
        while (scale > 0 && (scale > 28 || BigInteger.Abs(value) > MaxDecimal) && value % 10 == 0)
        {
            value /= 10;
            scale--;
        }
        if (scale > 28 || BigInteger.Abs(value) > MaxDecimal)
            throw new OverflowException($"Argument {_argument} holds a Decimal with a scale of {_scale}, which does not fit Decimal.");
        var magnitude = BigInteger.Abs(value);
        var lowBits = (ulong)(magnitude & ulong.MaxValue);
        return new decimal((int)lowBits, (int)(lowBits >> 32), (int)(uint)(magnitude >> 64), value.Sign < 0, (byte)scale);
    }

    private static readonly BigInteger MaxDecimal = new(decimal.MaxValue);

    private DateTime GetDateTime(int row)
    {
        var i = _offset + row;
        long ticks;
        try
        {
            ticks = _type switch
            {
                ArrowType.Date32 => checked(((int*)_values)[i] * TimeSpan.TicksPerDay),
                ArrowType.Date64 => checked(((long*)_values)[i] * TimeSpan.TicksPerMillisecond),
                ArrowType.Timestamp => _unit switch
                {
                    's' => checked(((long*)_values)[i] * TimeSpan.TicksPerSecond),
                    'm' => checked(((long*)_values)[i] * TimeSpan.TicksPerMillisecond),
                    'u' => checked(((long*)_values)[i] * 10),
                    // floored, as the other units are
                    _ => ((long*)_values)[i] / 100 - (((long*)_values)[i] % 100 < 0 ? 1 : 0),
                },
                _ => throw CannotRead(typeof(DateTime)),
            };
            ticks = checked(ticks + UnixEpochTicks);
        }
        catch (OverflowException)
        {
            ticks = -1;
        }
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            throw new ArgumentOutOfRangeException(nameof(row), $"Argument {_argument} is outside the range of DateTime in row {row}.");
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    private Guid GetGuid(int row)
    {
        if (_type != ArrowType.Uuid && (_type != ArrowType.FixedSizeBinary || _width != 16))
            throw CannotRead(typeof(Guid));
        // the bytes of the UUID in the order it is written in
        var bytes = new ReadOnlySpan<byte>(_values + (_offset + row) * 16, 16);
        return new Guid(BinaryPrimitives.ReadInt32BigEndian(bytes), BinaryPrimitives.ReadInt16BigEndian(bytes.Slice(4)),
            BinaryPrimitives.ReadInt16BigEndian(bytes.Slice(6)), bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15]);
    }

    private string GetString(int row)
    {
        var bytes = GetSpan(row, typeof(string));
        try
        {
            // not through a pointer, which is null for an empty value
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidOperationException($"Argument {_argument} is not valid UTF-8 in row {row}: take it as byte[].", e);
        }
    }

    private byte[] GetBytes(int row) => GetSpan(row, typeof(byte[])).ToArray();

    private ReadOnlySpan<byte> GetSpan(int row, Type target)
    {
        var i = _offset + row;
        switch (_type)
        {
            case ArrowType.Utf8 or ArrowType.Binary:
                var start = ((int*)_values)[i];
                return new ReadOnlySpan<byte>(_data + start, ((int*)_values)[i + 1] - start);
            case ArrowType.LargeUtf8 or ArrowType.LargeBinary:
                var largeStart = ((long*)_values)[i];
                return new ReadOnlySpan<byte>(_data + largeStart, checked((int)(((long*)_values)[i + 1] - largeStart)));
            case ArrowType.FixedSizeBinary or ArrowType.Uuid:
                return new ReadOnlySpan<byte>(_values + i * _width, _width);
            default:
                throw CannotRead(target);
        }
    }

    private InvalidCastException CannotRead(Type target) =>
        new($"Argument {_argument} ({_declaredType}) arrives as Arrow type '{_format}', which a scalar function cannot read as {target.Name}.");

    private OverflowException DoesNotFit(object value, Type target) =>
        new($"Argument {_argument} holds {value}, which does not fit {target.Name}.");

    private NotSupportedException Unsupported() =>
        new($"Argument {_argument} ({_declaredType}) arrives as Arrow type '{_format}', which a scalar function cannot read.");

    private ArrowType Parse(string format, byte* metadata, out int width, out int scale, out char unit)
    {
        (width, scale, unit) = (0, 0, '\0');
        switch (format)
        {
            case "b": return ArrowType.Boolean;
            case "c": return ArrowType.Int8;
            case "s": return ArrowType.Int16;
            case "i": return ArrowType.Int32;
            case "l": return ArrowType.Int64;
            case "C": return ArrowType.UInt8;
            case "S": return ArrowType.UInt16;
            case "I": return ArrowType.UInt32;
            case "L": return ArrowType.UInt64;
            case "f": return ArrowType.Float32;
            case "g": return ArrowType.Float64;
            case "u": return ArrowType.Utf8;
            case "U": return ArrowType.LargeUtf8;
            case "z": return ArrowType.Binary;
            case "Z": return ArrowType.LargeBinary;
            case "tdD": return ArrowType.Date32;
            case "tdm": return ArrowType.Date64;
        }
        // tss:, tsm:, tsu: and tsn:, followed by the time zone, which an instant does not need
        if (format.Length >= 4 && format.StartsWith("ts", StringComparison.Ordinal) && format[3] == ':' && "smun".IndexOf(format[2]) >= 0)
        {
            unit = format[2];
            return ArrowType.Timestamp;
        }
        if (format.StartsWith("w:", StringComparison.Ordinal) && int.TryParse(format.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out width) && width > 0)
            return width == 16 && ExtensionName(metadata) == "arrow.uuid" ? ArrowType.Uuid : ArrowType.FixedSizeBinary;
        // d:precision,scale[,bit width]
        var parts = format.StartsWith("d:", StringComparison.Ordinal) ? format.Substring(2).Split(',') : [];
        if (parts.Length is 2 or 3 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out scale)
            && (parts.Length == 2 || parts[2] is "128" or "256"))
        {
            width = parts.Length == 2 || parts[2] == "128" ? 16 : 32;
            return ArrowType.Decimal;
        }
        throw Unsupported();
    }

    // The value of ARROW:extension:name in the metadata: an int32 count, then length-prefixed keys and values.
    private static string? ExtensionName(byte* metadata)
    {
        if (metadata is null)
            return null;
        var p = metadata;
        var count = *(int*)p;
        p += 4;
        for (var i = 0; i < count; i++)
        {
            var keyLength = *(int*)p;
            var key = Encoding.UTF8.GetString(p + 4, keyLength);
            p += 4 + keyLength;
            var valueLength = *(int*)p;
            if (key == "ARROW:extension:name")
                return Encoding.UTF8.GetString(p + 4, valueLength);
            p += 4 + valueLength;
        }
        return null;
    }
}

/// <summary>
/// The result of a batch, built in native memory that chDB takes over: the release callback of the exported
/// array frees it, on whatever thread chDB releases it. The column refuses to be written once the call is over.
/// </summary>
internal abstract unsafe class ResultColumn : IScalarFunctionWriter
{
    private const long NullableFlag = 2; // ARROW_FLAG_NULLABLE

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseArrayDelegate(ArrowArray* array);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ReleaseSchemaDelegate(ArrowSchema* schema);

    // static, so that the native entry points stay valid for as long as chDB holds a result
    private static readonly ReleaseArrayDelegate ReleaseArrayInstance = ReleaseArray;
    private static readonly ReleaseSchemaDelegate ReleaseSchemaInstance = ReleaseSchema;
    private static readonly IntPtr ReleaseArrayPointer = Marshal.GetFunctionPointerForDelegate(ReleaseArrayInstance);
    private static readonly IntPtr ReleaseSchemaPointer = Marshal.GetFunctionPointerForDelegate(ReleaseSchemaInstance);

    // the formats of the exported schemas, which they point to for as long as the process runs
    private static readonly Dictionary<string, IntPtr> Formats = new[] { "b", "c", "s", "i", "l", "C", "S", "I", "L", "f", "g", "u", "z", "tsu:UTC" }
        .ToDictionary(format => format, Marshal.StringToHGlobalAnsi);
    private static readonly IntPtr EmptyName = Marshal.StringToHGlobalAnsi("");

    // arrays exported to chDB and not released yet, for the tests
    internal static long Unreleased;

    protected readonly int Rows;
    private readonly IntPtr _format;
    private readonly Type _type; // what the function returns, for the messages
    private byte* _validity; // a bit per row, set once the row is written
    private bool _closed;

    protected ResultColumn(string format, Type type, int rows)
    {
        _format = Formats[format];
        _type = type;
        Rows = rows;
        _validity = Allocate((rows + 7) / 8);
    }

    /// <summary>
    /// What builds the results of a function returning <paramref name="type"/>.
    /// </summary>
    internal static Func<int, ResultColumn> Factory(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(bool))
            return rows => new BooleanResult(rows);
        // chDB parses a decimal or a UUID from its text into the declared type
        if (t == typeof(string) || t == typeof(decimal) || t == typeof(Guid))
            return rows => new VariableWidthResult(binary: false, t, rows);
        if (t == typeof(byte[]))
            return rows => new VariableWidthResult(binary: true, t, rows);
        var arrow =
            t == typeof(sbyte) ? ArrowType.Int8 :
            t == typeof(short) ? ArrowType.Int16 :
            t == typeof(int) ? ArrowType.Int32 :
            t == typeof(long) ? ArrowType.Int64 :
            t == typeof(byte) ? ArrowType.UInt8 :
            t == typeof(ushort) ? ArrowType.UInt16 :
            t == typeof(uint) ? ArrowType.UInt32 :
            t == typeof(ulong) ? ArrowType.UInt64 :
            t == typeof(float) ? ArrowType.Float32 :
            t == typeof(double) ? ArrowType.Float64 :
            t == typeof(DateTime) ? ArrowType.Timestamp :
            throw new ArgumentException($"A scalar function cannot return {type}.", "function");
        return rows => new FixedWidthResult(arrow, t, rows);
    }

    public void WriteNull(int row)
    {
        CheckRow(row);
        Write<object?>(row, null);
    }

    public void WriteValue<T>(T value, int row)
    {
        CheckRow(row);
        Write(row, value);
    }

    /// <summary>
    /// Writes a row, which the caller knows is in the batch.
    /// </summary>
    internal void Write<T>(int row, T value)
    {
        // A nullable value type writes as the type under it, through a reference to it: the switch below boxes
        // it, but no other value type. typeof(T) is a constant for the JIT, which drops all but one test.
        if (typeof(T) == typeof(long?)) { WriteNullable(row, __refvalue(__makeref(value), long?)); return; }
        if (typeof(T) == typeof(int?)) { WriteNullable(row, __refvalue(__makeref(value), int?)); return; }
        if (typeof(T) == typeof(short?)) { WriteNullable(row, __refvalue(__makeref(value), short?)); return; }
        if (typeof(T) == typeof(sbyte?)) { WriteNullable(row, __refvalue(__makeref(value), sbyte?)); return; }
        if (typeof(T) == typeof(ulong?)) { WriteNullable(row, __refvalue(__makeref(value), ulong?)); return; }
        if (typeof(T) == typeof(uint?)) { WriteNullable(row, __refvalue(__makeref(value), uint?)); return; }
        if (typeof(T) == typeof(ushort?)) { WriteNullable(row, __refvalue(__makeref(value), ushort?)); return; }
        if (typeof(T) == typeof(byte?)) { WriteNullable(row, __refvalue(__makeref(value), byte?)); return; }
        if (typeof(T) == typeof(double?)) { WriteNullable(row, __refvalue(__makeref(value), double?)); return; }
        if (typeof(T) == typeof(float?)) { WriteNullable(row, __refvalue(__makeref(value), float?)); return; }
        if (typeof(T) == typeof(bool?)) { WriteNullable(row, __refvalue(__makeref(value), bool?)); return; }
        if (typeof(T) == typeof(decimal?)) { WriteNullable(row, __refvalue(__makeref(value), decimal?)); return; }
        if (typeof(T) == typeof(DateTime?)) { WriteNullable(row, __refvalue(__makeref(value), DateTime?)); return; }
        if (typeof(T) == typeof(Guid?)) { WriteNullable(row, __refvalue(__makeref(value), Guid?)); return; }

        var written = value switch
        {
            null => ClearValue(row),
            bool v => SetBoolean(row, v),
            sbyte v => SetInt64(row, v),
            short v => SetInt64(row, v),
            int v => SetInt64(row, v),
            long v => SetInt64(row, v),
            byte v => SetUInt64(row, v),
            ushort v => SetUInt64(row, v),
            uint v => SetUInt64(row, v),
            ulong v => SetUInt64(row, v),
            float v => SetDouble(row, v),
            double v => SetDouble(row, v),
            decimal v => SetDecimal(row, v),
            DateTime v => SetDateTime(row, v),
            Guid v => SetGuid(row, v),
            string v => SetString(row, v),
            byte[] v => SetBytes(row, v),
            _ => false,
        };
        if (!written)
            throw new InvalidCastException($"A scalar function returning {_type.Name} cannot write {value!.GetType().Name}.");
        if (value is null)
            _validity[row >> 3] &= (byte)~(1 << (row & 7));
        else
            _validity[row >> 3] |= (byte)(1 << (row & 7));
    }

    private void WriteNullable<V>(int row, V? value) where V : struct
    {
        if (value.HasValue)
            Write(row, value.GetValueOrDefault());
        else
            Write<object?>(row, null);
    }

    /// <summary>
    /// Hands the result over to chDB: on return chDB owns the native memory, and frees it with the release
    /// callbacks of the schema and the array.
    /// </summary>
    internal void Export(ArrowSchema* schema, ArrowArray* array)
    {
        var buffers = (void**)Allocate(3 * sizeof(void*));
        long count;
        try
        {
            count = 1 + TakeBuffers(buffers + 1);
        }
        catch
        {
            Marshal.FreeHGlobal((IntPtr)buffers);
            throw;
        }
        long valid = 0;
        for (var i = 0; i < (Rows + 7) / 8; i++)
            valid += CountBits(_validity[i]);
        // the bits past the last row are clear, so they count no row
        var nulls = Rows - valid;
        if (nulls == 0)
            Marshal.FreeHGlobal((IntPtr)_validity);
        else
            buffers[0] = _validity;
        _validity = null;

        *array = new ArrowArray
        {
            Length = Rows,
            NullCount = nulls,
            BufferCount = count,
            Buffers = buffers,
            Release = ReleaseArrayPointer,
        };
        *schema = new ArrowSchema
        {
            Format = (byte*)_format,
            Name = (byte*)EmptyName,
            Flags = NullableFlag,
            Release = ReleaseSchemaPointer,
        };
        Interlocked.Increment(ref Unreleased);
    }

    /// <summary>
    /// Ends the call: frees what was not handed over to chDB.
    /// </summary>
    internal void Close()
    {
        _closed = true;
        Marshal.FreeHGlobal((IntPtr)_validity);
        _validity = null;
        FreeBuffers();
    }

    // Moves the buffers after the validity bitmap into the array of buffers, returning how many.
    protected abstract int TakeBuffers(void** buffers);

    protected abstract void FreeBuffers();

    protected virtual bool ClearValue(int row) => true;

    protected virtual bool SetBoolean(int row, bool value) => false;

    protected virtual bool SetInt64(int row, long value) => false;

    protected virtual bool SetUInt64(int row, ulong value) => false;

    protected virtual bool SetDouble(int row, double value) => false;

    protected virtual bool SetDecimal(int row, decimal value) => false;

    protected virtual bool SetDateTime(int row, DateTime value) => false;

    protected virtual bool SetGuid(int row, Guid value) => false;

    protected virtual bool SetString(int row, string value) => false;

    protected virtual bool SetBytes(int row, byte[] value) => false;

    protected OverflowException DoesNotFit(object value) =>
        new($"A scalar function returning {_type.Name} cannot write {value}, which does not fit.");

    // zeroed, and never empty: Arrow wants a buffer even for no rows
    protected static byte* Allocate(long size)
    {
        size = Math.Max(size, 1);
        var p = (byte*)Marshal.AllocHGlobal((IntPtr)size);
        new Span<byte>(p, checked((int)size)).Clear();
        return p;
    }

    private static int CountBits(byte b)
    {
        var count = 0;
        for (; b != 0; b &= (byte)(b - 1))
            count++;
        return count;
    }

    private void CheckRow(int row)
    {
        if (_closed)
            throw new ObjectDisposedException(nameof(IScalarFunctionWriter), "The result of a scalar function can be written during its call only.");
        if ((uint)row >= (uint)Rows)
            throw new ArgumentOutOfRangeException(nameof(row), row, $"The batch has {Rows} rows.");
    }

    // chDB may call them on any thread, after moving the structs; everything they free is in the structs
    private static void ReleaseArray(ArrowArray* array)
    {
        for (var i = 0; i < array->BufferCount; i++)
            Marshal.FreeHGlobal((IntPtr)array->Buffers[i]);
        Marshal.FreeHGlobal((IntPtr)array->Buffers);
        array->Release = IntPtr.Zero;
        Interlocked.Decrement(ref Unreleased);
    }

    private static void ReleaseSchema(ArrowSchema* schema) => schema->Release = IntPtr.Zero;
}

// Integers, floating-point numbers and timestamps: one value of a fixed width per row.
internal sealed unsafe class FixedWidthResult : ResultColumn
{
    private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1).Ticks;

    private readonly ArrowType _type;
    private byte* _values;

    internal FixedWidthResult(ArrowType type, Type clrType, int rows) : base(Format(type), clrType, rows)
    {
        _type = type;
        _values = Allocate((long)rows * Width(type));
    }

    protected override int TakeBuffers(void** buffers)
    {
        buffers[0] = _values;
        _values = null;
        return 1;
    }

    protected override void FreeBuffers()
    {
        Marshal.FreeHGlobal((IntPtr)_values);
        _values = null;
    }

    protected override bool SetInt64(int row, long value)
    {
        switch (_type)
        {
            case ArrowType.Int8:
                ((sbyte*)_values)[row] = value >= sbyte.MinValue && value <= sbyte.MaxValue ? (sbyte)value : throw DoesNotFit(value);
                return true;
            case ArrowType.Int16:
                ((short*)_values)[row] = value >= short.MinValue && value <= short.MaxValue ? (short)value : throw DoesNotFit(value);
                return true;
            case ArrowType.Int32:
                ((int*)_values)[row] = value >= int.MinValue && value <= int.MaxValue ? (int)value : throw DoesNotFit(value);
                return true;
            case ArrowType.Int64:
                ((long*)_values)[row] = value;
                return true;
            case ArrowType.Float32:
                ((float*)_values)[row] = value;
                return true;
            case ArrowType.Float64:
                ((double*)_values)[row] = value;
                return true;
            case ArrowType.Timestamp:
                return false;
            default: // the unsigned types
                return value >= 0 ? SetUInt64(row, (ulong)value) : throw DoesNotFit(value);
        }
    }

    protected override bool SetUInt64(int row, ulong value)
    {
        switch (_type)
        {
            case ArrowType.UInt8:
                _values[row] = value <= byte.MaxValue ? (byte)value : throw DoesNotFit(value);
                return true;
            case ArrowType.UInt16:
                ((ushort*)_values)[row] = value <= ushort.MaxValue ? (ushort)value : throw DoesNotFit(value);
                return true;
            case ArrowType.UInt32:
                ((uint*)_values)[row] = value <= uint.MaxValue ? (uint)value : throw DoesNotFit(value);
                return true;
            case ArrowType.UInt64:
                ((ulong*)_values)[row] = value;
                return true;
            case ArrowType.Float32:
                ((float*)_values)[row] = value;
                return true;
            case ArrowType.Float64:
                ((double*)_values)[row] = value;
                return true;
            case ArrowType.Timestamp:
                return false;
            default: // the signed types
                return value <= long.MaxValue ? SetInt64(row, (long)value) : throw DoesNotFit(value);
        }
    }

    protected override bool SetDouble(int row, double value)
    {
        switch (_type)
        {
            case ArrowType.Float32: ((float*)_values)[row] = (float)value; return true;
            case ArrowType.Float64: ((double*)_values)[row] = value; return true;
            default: return false;
        }
    }

    // microseconds since 1970, UTC; a DateTime of an unspecified kind is taken as UTC
    protected override bool SetDateTime(int row, DateTime value)
    {
        if (_type != ArrowType.Timestamp)
            return false;
        var ticks = (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).Ticks - UnixEpochTicks;
        ((long*)_values)[row] = ticks / 10 - (ticks % 10 < 0 ? 1 : 0);
        return true;
    }

    private static string Format(ArrowType type) => type switch
    {
        ArrowType.Int8 => "c",
        ArrowType.Int16 => "s",
        ArrowType.Int32 => "i",
        ArrowType.Int64 => "l",
        ArrowType.UInt8 => "C",
        ArrowType.UInt16 => "S",
        ArrowType.UInt32 => "I",
        ArrowType.UInt64 => "L",
        ArrowType.Float32 => "f",
        ArrowType.Float64 => "g",
        _ => "tsu:UTC",
    };

    private static int Width(ArrowType type) => type switch
    {
        ArrowType.Int8 or ArrowType.UInt8 => 1,
        ArrowType.Int16 or ArrowType.UInt16 => 2,
        ArrowType.Int32 or ArrowType.UInt32 or ArrowType.Float32 => 4,
        _ => 8,
    };
}

// Arrow booleans: a bit per row.
internal sealed unsafe class BooleanResult : ResultColumn
{
    private byte* _values;

    internal BooleanResult(int rows) : base("b", typeof(bool), rows) => _values = Allocate((rows + 7) / 8);

    protected override int TakeBuffers(void** buffers)
    {
        buffers[0] = _values;
        _values = null;
        return 1;
    }

    protected override void FreeBuffers()
    {
        Marshal.FreeHGlobal((IntPtr)_values);
        _values = null;
    }

    protected override bool SetBoolean(int row, bool value)
    {
        if (value)
            _values[row >> 3] |= (byte)(1 << (row & 7));
        else
            _values[row >> 3] &= (byte)~(1 << (row & 7));
        return true;
    }
}

// Arrow UTF-8 or binary strings, kept as CLR objects until the export lays them out.
internal sealed unsafe class VariableWidthResult : ResultColumn
{
    private readonly bool _binary;
    private readonly object?[] _values; // string or byte[]
    private int* _offsets;
    private byte* _data;

    internal VariableWidthResult(bool binary, Type clrType, int rows) : base(binary ? "z" : "u", clrType, rows)
    {
        _binary = binary;
        _values = new object?[rows];
    }

    protected override bool ClearValue(int row)
    {
        _values[row] = null;
        return true;
    }

    protected override bool SetString(int row, string value)
    {
        _values[row] = value;
        return true;
    }

    // a copy: the function may fill the same array again for the next row
    protected override bool SetBytes(int row, byte[] value)
    {
        if (!_binary)
            return false;
        _values[row] = value.Clone();
        return true;
    }

    protected override bool SetDecimal(int row, decimal value) => !_binary && SetString(row, value.ToString(CultureInfo.InvariantCulture));

    protected override bool SetGuid(int row, Guid value) => !_binary && SetString(row, value.ToString());

    protected override int TakeBuffers(void** buffers)
    {
        _offsets = (int*)Allocate(((long)Rows + 1) * sizeof(int));
        long size = 0;
        for (var row = 0; row < Rows; row++)
        {
            size += _values[row] switch
            {
                string s => Encoding.UTF8.GetByteCount(s),
                byte[] b => b.Length,
                _ => 0,
            };
            if (size > int.MaxValue)
                throw new InvalidOperationException("The results of a batch of a scalar function exceed 2 GiB of strings.");
            _offsets[row + 1] = (int)size;
        }
        _data = Allocate(size);
        for (var row = 0; row < Rows; row++)
        {
            var target = new Span<byte>(_data + _offsets[row], _offsets[row + 1] - _offsets[row]);
            if (_values[row] is string s)
                Encoding.UTF8.GetBytes(s.AsSpan(), target);
            else if (_values[row] is byte[] b)
                b.CopyTo(target);
        }
        buffers[0] = _offsets;
        buffers[1] = _data;
        _offsets = null;
        _data = null;
        return 2;
    }

    protected override void FreeBuffers()
    {
        Marshal.FreeHGlobal((IntPtr)_offsets);
        Marshal.FreeHGlobal((IntPtr)_data);
        _offsets = null;
        _data = null;
    }
}
