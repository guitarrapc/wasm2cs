using System.Buffers.Binary;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>Writes a tree (<see cref="FuncIr"/>) back as a function body: instructions and the final end.</summary>
internal sealed class TreeEncoder
{
    private readonly List<byte> _out = new(256);
    private readonly List<Node> _labels = [];

    public static byte[] Encode(FuncIr f)
    {
        var e = new TreeEncoder();
        e._labels.Add(f.Body);
        foreach (var s in f.Body.Body!) e.Write(s);
        e._out.Add(0x0B);
        return [.. e._out];
    }

    private void Write(Node n)
    {
        if (n.Kind != NodeKind.If) foreach (var o in n.Ops) Write(o);
        switch (n.Kind)
        {
            case NodeKind.Const:
                _out.Add((byte)n.Op);
                switch (n.Op)
                {
                    case 0x41: S64((int)(uint)n.Bits); break;
                    case 0x42: S64((long)n.Bits); break;
                    case 0x43: { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)n.Bits); _out.AddRange(b); break; }
                    default: { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, n.Bits); _out.AddRange(b); break; }
                }
                break;
            case NodeKind.LocalGet or NodeKind.LocalSet or NodeKind.LocalTee or NodeKind.GlobalGet or NodeKind.GlobalSet
                or NodeKind.Call or NodeKind.MemorySize or NodeKind.MemoryGrow:
                _out.Add((byte)n.Op);
                U64((uint)n.Index);
                break;
            case NodeKind.CallIndirect:
                _out.Add(0x11);
                U64((uint)n.Index);
                U64((uint)n.Index2);
                break;
            case NodeKind.Load or NodeKind.Store:
                _out.Add((byte)n.Op);
                if (n.Index == 0) U64((uint)n.Index2);
                else { U64((uint)n.Index2 | 0x40); U64((uint)n.Index); }
                U64(n.Bits);
                break;
            case NodeKind.Numeric:
                if (n.Op > 0xFF) { _out.Add((byte)(n.Op >> 8)); U64((uint)(n.Op & 0xFF)); }
                else _out.Add((byte)n.Op);
                break;
            case NodeKind.Select:
                if (n.Op == 0x1B) _out.Add(0x1B);
                else { _out.Add(0x1C); _out.Add(1); _out.Add((byte)n.Type!.Value); }
                break;
            case NodeKind.Drop: _out.Add(0x1A); break;
            case NodeKind.Block or NodeKind.Loop or NodeKind.If:
                if (n.Kind == NodeKind.If) Write(n.Ops[0]);
                _out.Add((byte)n.Op);
                _out.Add(n.BlockType is { } bt ? (byte)bt : (byte)0x40);
                _labels.Add(n);
                foreach (var s in n.Body!) Write(s);
                if (n.Else != null)
                {
                    _out.Add(0x05);
                    foreach (var s in n.Else) Write(s);
                }
                _labels.RemoveAt(_labels.Count - 1);
                _out.Add(0x0B);
                break;
            case NodeKind.Br or NodeKind.BrIf:
                _out.Add((byte)n.Op);
                U64(Depth(n.Target!));
                break;
            case NodeKind.BrTable:
                _out.Add(0x0E);
                U64((uint)n.Targets!.Length);
                foreach (var t in n.Targets) U64(Depth(t));
                U64(Depth(n.Target!));
                break;
            case NodeKind.Return: _out.Add(0x0F); break;
            case NodeKind.Unreachable: _out.Add(0x00); break;
            case NodeKind.Nop: _out.Add(0x01); break;
            case NodeKind.Other: _out.AddRange(n.Raw!); break;
            default: throw new InvalidOperationException(n.Kind.ToString());
        }
    }

    private uint Depth(Node target)
    {
        int i = _labels.LastIndexOf(target);
        if (i < 0) throw new InvalidOperationException("branch to a construct it is not inside");
        return (uint)(_labels.Count - 1 - i);
    }

    private void U64(ulong v)
    {
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            _out.Add(b);
        } while (v != 0);
    }

    private void S64(long v)
    {
        while (true)
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if ((v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0)) { _out.Add(b); return; }
            _out.Add((byte)(b | 0x80));
        }
    }
}
