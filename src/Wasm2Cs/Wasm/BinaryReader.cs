using System.Buffers.Binary;
using System.Text;

namespace Wasm2Cs.Wasm;

public sealed class WasmFormatException(string message) : Exception(message);

/// <summary>A cursor over WebAssembly binary data with LEB128 decoding.</summary>
public ref struct WasmReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public WasmReader(ReadOnlySpan<byte> data, int pos = 0)
    {
        _data = data;
        _pos = pos;
    }

    public int Position
    {
        readonly get => _pos;
        set => _pos = value;
    }

    public readonly int Length => _data.Length;
    public readonly bool AtEnd => _pos >= _data.Length;

    public byte ReadByte()
    {
        if (_pos >= _data.Length) throw new WasmFormatException("unexpected end");
        return _data[_pos++];
    }

    public readonly byte PeekByte()
    {
        if (_pos >= _data.Length) throw new WasmFormatException("unexpected end");
        return _data[_pos];
    }

    public ReadOnlySpan<byte> ReadBytes(int n)
    {
        if (n < 0 || _pos + n > _data.Length) throw new WasmFormatException("unexpected end");
        var s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public uint ReadU32()
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            if (shift == 28 && (b & 0x70) != 0) throw new WasmFormatException("integer too large");
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift > 28) throw new WasmFormatException("integer representation too long");
        }
    }

    public ulong ReadU64()
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            byte b = ReadByte();
            if (shift == 63 && (b & 0x7E) != 0) throw new WasmFormatException("integer too large");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift > 63) throw new WasmFormatException("integer representation too long");
        }
    }

    public int ReadS32()
    {
        int result = 0;
        int shift = 0;
        byte b;
        while (true)
        {
            b = ReadByte();
            if (shift == 28)
            {
                // Remaining bits must be a sign extension of bit 3.
                int top = b & 0x70;
                bool neg = (b & 0x08) != 0;
                if ((b & 0x80) != 0 || (neg ? top != 0x70 : top != 0))
                    throw new WasmFormatException("integer too large");
            }
            result |= (b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0) break;
            if (shift > 28) throw new WasmFormatException("integer representation too long");
        }
        if (shift < 32 && (b & 0x40) != 0) result |= -1 << shift;
        return result;
    }

    public long ReadS64()
    {
        long result = 0;
        int shift = 0;
        byte b;
        while (true)
        {
            b = ReadByte();
            if (shift == 63)
            {
                int top = b & 0x7F;
                if ((b & 0x80) != 0 || (top != 0 && top != 0x7F))
                    throw new WasmFormatException("integer too large");
            }
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0) break;
            if (shift > 63) throw new WasmFormatException("integer representation too long");
        }
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    /// <summary>Reads a signed 33-bit LEB (block types).</summary>
    public long ReadS33()
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = ReadByte();
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            if (shift > 35) throw new WasmFormatException("integer representation too long");
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    public uint ReadFixedU32()
    {
        var v = BinaryPrimitives.ReadUInt32LittleEndian(ReadBytes(4));
        return v;
    }

    public ulong ReadFixedU64() => BinaryPrimitives.ReadUInt64LittleEndian(ReadBytes(8));

    public string ReadName()
    {
        int len = (int)ReadU32();
        var bytes = ReadBytes(len);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new WasmFormatException("malformed UTF-8 encoding");
        }
    }

    public ValType ReadValType()
    {
        byte b = ReadByte();
        return b switch
        {
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B => (ValType)b,
            0x70 or 0x6F or 0x69 or 0x6E or 0x6D or 0x6C or 0x6B or 0x6A or 0x71 or 0x73 or 0x72 or 0x74 => AbstractValType(b),
            // (ref null ht) and (ref ht): kept as the representation of the heap type, since
            // nullability and the exact type change nothing the code holds.
            0x63 or 0x64 => ReadHeapType(),
            _ => throw new WasmFormatException($"unsupported value type 0x{b:x2}"),
        };
    }

    /// <summary>
    /// A heap type (ref.null's immediate, and the heap type of a reference type), as the value
    /// type that holds its references: functions, a function type index and nofunc are
    /// <see cref="ValType.FuncRef"/>, extern and noextern <see cref="ValType.ExternRef"/>, exn and
    /// noexn <see cref="ValType.ExnRef"/>.
    /// </summary>
    public ValType ReadHeapType()
    {
        long h = ReadS33();
        // A type index: function and GC references are both held as objects, so which one does
        // not matter in code (the parser resolves it where it does, with Module.ValTypeOf).
        if (h >= 0) return ValType.FuncRef;
        return AbstractValType((byte)(h & 0x7F));
    }

    /// <summary>Reads a value or storage type as written (see <see cref="PType"/>).</summary>
    public PType ReadPType()
    {
        byte b = ReadByte();
        return b switch
        {
            0x63 or 0x64 => new PType(b, ReadS33()),
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x78 or 0x77 => new PType(b),
            0x70 or 0x6F or 0x69 or 0x6E or 0x6D or 0x6C or 0x6B or 0x6A or 0x71 or 0x73 or 0x72 or 0x74 => PType.FromByte(b),
            _ => throw new WasmFormatException($"unsupported value type 0x{b:x2}"),
        };
    }

    /// <summary>The value type of an abstract heap type's references.</summary>
    public static ValType AbstractValType(byte b) => b switch
    {
        0x70 or 0x73 => ValType.FuncRef,
        0x6F or 0x72 => ValType.ExternRef,
        0x69 or 0x74 => ValType.ExnRef,
        0x6E or 0x6D or 0x6C or 0x6B or 0x6A or 0x71 => ValType.AnyRef,
        _ => throw new WasmFormatException($"malformed heap type 0x{b:x2}"),
    };

    /// <summary>Skips a block type: empty, a value type (one byte, or a reference type with its heap type) or a type index.</summary>
    public void SkipBlockType()
    {
        byte b = PeekByte();
        if (b is 0x63 or 0x64) { ReadByte(); ReadS33(); }
        else if (b == 0x40 || (b & 0xC0) == 0x40) ReadByte();
        else ReadS33();
    }
}
