using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace ChDb;

/// <summary>
/// Arrow C data in native memory, as chDB hands it to a scalar function: an array of a format and its buffers, a
/// struct array of such children, or the zeroed schema and array that a function fills with its result. It frees
/// what it allocated, children included, when disposed.
/// </summary>
internal sealed unsafe class NativeArrow : IDisposable
{
    private readonly List<IntPtr> _memory = new();
    private readonly List<NativeArrow> _children = new();

    internal ArrowSchema* Schema { get; }
    internal ArrowArray* Array { get; }

    /// <summary>
    /// A zeroed schema and array, as chDB passes them for the result.
    /// </summary>
    internal NativeArrow()
    {
        Schema = (ArrowSchema*)Allocate(sizeof(ArrowSchema));
        Array = (ArrowArray*)Allocate(sizeof(ArrowArray));
    }

    /// <summary>
    /// An array of <paramref name="length"/> values without NULLs or an offset, which the test can set on
    /// <see cref="Array"/>. A buffer is null when it is absent, such as a validity bitmap.
    /// </summary>
    internal NativeArrow(string format, long length, params byte[]?[] buffers) : this()
    {
        Schema->Format = (byte*)Copy(Encoding.ASCII.GetBytes(format + "\0"));
        var pointers = (void**)Allocate(buffers.Length * sizeof(void*));
        for (var i = 0; i < buffers.Length; i++)
            pointers[i] = buffers[i] is { } buffer ? (void*)Copy(buffer) : null;
        *Array = new ArrowArray { Length = length, BufferCount = buffers.Length, Buffers = pointers };
    }

    /// <summary>
    /// A struct array of the children, as a function's arguments arrive.
    /// </summary>
    internal static NativeArrow Struct(long length, params NativeArrow[] children)
    {
        var parent = new NativeArrow("+s", length, [null]);
        parent._children.AddRange(children);
        var schemas = (ArrowSchema**)parent.Allocate(children.Length * sizeof(void*));
        var arrays = (ArrowArray**)parent.Allocate(children.Length * sizeof(void*));
        for (var i = 0; i < children.Length; i++)
        {
            schemas[i] = children[i].Schema;
            arrays[i] = children[i].Array;
        }
        parent.Schema->ChildCount = parent.Array->ChildCount = children.Length;
        parent.Schema->Children = schemas;
        parent.Array->Children = arrays;
        return parent;
    }

    /// <summary>
    /// Sets the metadata of the schema: an int32 count, then length-prefixed keys and values.
    /// </summary>
    internal NativeArrow WithMetadata(params (string Key, string Value)[] pairs)
    {
        var bytes = new List<byte>(BitConverter.GetBytes(pairs.Length));
        foreach (var (key, value) in pairs)
        {
            foreach (var text in new[] { key, value })
            {
                bytes.AddRange(BitConverter.GetBytes(Encoding.UTF8.GetByteCount(text)));
                bytes.AddRange(Encoding.UTF8.GetBytes(text));
            }
        }
        Schema->Metadata = (byte*)Copy(bytes.ToArray());
        return this;
    }

    /// <summary>
    /// The array as the argument a scalar function reads, for a batch of <paramref name="rows"/>.
    /// </summary>
    internal ArrowColumn Column(int rows, long parentOffset = 0, string declaredType = "Test") =>
        new(1, declaredType, Schema, Array, parentOffset, rows);

    internal static byte[] Values<T>(params T[] values) where T : unmanaged =>
        MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    // a bitmap of the bits, the first in the lowest bit of the first byte
    internal static byte[] Bits(params bool[] bits)
    {
        var bytes = new byte[(bits.Length + 7) / 8];
        for (var i = 0; i < bits.Length; i++)
        {
            if (bits[i])
                bytes[i >> 3] |= (byte)(1 << (i & 7));
        }
        return bytes;
    }

    // the int32 offsets and the data of variable-width values; int64 offsets if large
    internal static (byte[] Offsets, byte[] Data) Strings(bool large, params byte[][] values)
    {
        var offsets = new long[values.Length + 1];
        for (var i = 0; i < values.Length; i++)
            offsets[i + 1] = offsets[i] + values[i].Length;
        var data = values.SelectMany(value => value).ToArray();
        return (large ? Values(offsets) : Values(System.Array.ConvertAll(offsets, offset => (int)offset)), data);
    }

    internal static (byte[] Offsets, byte[] Data) Strings(bool large, params string[] values) =>
        Strings(large, System.Array.ConvertAll(values, Encoding.UTF8.GetBytes));

    // little-endian two's complement integers of width bytes, as Arrow decimals hold them
    internal static byte[] Decimals(int width, params BigInteger[] values) =>
        values.SelectMany(value =>
        {
            var bytes = new byte[width];
            if (value.Sign < 0)
                bytes.AsSpan().Fill(0xFF);
            value.ToByteArray().CopyTo(bytes, 0);
            return bytes;
        }).ToArray();

    /// <summary>
    /// Calls the release callbacks that are set, as chDB does with a result it took over.
    /// </summary>
    internal void Release()
    {
        if (Array->Release != IntPtr.Zero)
            ((delegate* unmanaged[Cdecl]<ArrowArray*, void>)(void*)Array->Release)(Array);
        if (Schema->Release != IntPtr.Zero)
            ((delegate* unmanaged[Cdecl]<ArrowSchema*, void>)(void*)Schema->Release)(Schema);
    }

    public void Dispose()
    {
        Release();
        foreach (var child in _children)
            child.Dispose();
        foreach (var memory in _memory)
            Marshal.FreeHGlobal(memory);
        _memory.Clear();
    }

    private IntPtr Allocate(int size)
    {
        var memory = Marshal.AllocHGlobal(Math.Max(size, 1));
        new Span<byte>((void*)memory, Math.Max(size, 1)).Clear();
        _memory.Add(memory);
        return memory;
    }

    private IntPtr Copy(byte[] bytes)
    {
        var memory = Allocate(bytes.Length);
        bytes.CopyTo(new Span<byte>((void*)memory, bytes.Length));
        return memory;
    }
}
