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
            0x7F or 0x7E or 0x7D or 0x7C or 0x7B or 0x70 or 0x6F or 0x69 => (ValType)b,
            _ => throw new WasmFormatException($"unsupported value type 0x{b:x2}"),
        };
    }
}
