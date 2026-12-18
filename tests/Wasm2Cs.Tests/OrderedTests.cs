using System.Runtime.InteropServices;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// <see cref="Ordered"/> reads and writes the same bytes as a plain access at every alignment
/// (acquire and release forms on arm64, the plain one after or before a barrier when misaligned),
/// and <c>--ordered-memory</c> routes a module's plain loads and stores through it.
/// </summary>
public sealed unsafe class OrderedTests
{
    [Fact]
    public void LoadsAndStoresAtEveryAlignment()
    {
        byte* buf = (byte*)NativeMemory.AlignedAlloc(64, 16);
        try
        {
            for (int at = 0; at < 16; at++)
            {
                new Span<byte>(buf, 64).Clear();
                Ordered.Store((ulong*)(buf + at), 0x0102030405060708UL);
                Assert.Equal(0x0102030405060708UL, Ordered.Load((ulong*)(buf + at)));
                Assert.Equal(0x05060708u, Ordered.Load((uint*)(buf + at)));
                Assert.Equal((ushort)0x0708, Ordered.Load((ushort*)(buf + at)));
                Assert.Equal((byte)0x08, Ordered.Load(buf + at));
                Ordered.Store((int*)(buf + at), -2);
                Assert.Equal(-2, Ordered.Load((int*)(buf + at)));
                Assert.Equal((short)-2, Ordered.Load((short*)(buf + at)));
                Assert.Equal((sbyte)-2, Ordered.Load((sbyte*)(buf + at)));
                Ordered.Store((short*)(buf + at), (short)0x1234);
                Assert.Equal(0x1234, *(short*)(buf + at));
                Ordered.Store((double*)(buf + at), 1.5);
                Assert.Equal(1.5, Ordered.Load((double*)(buf + at)));
                Ordered.Store((float*)(buf + at), -0.25f);
                Assert.Equal(-0.25f, Ordered.Load((float*)(buf + at)));
                Assert.Equal(0, buf[at + 8]);
                if (at > 0) Assert.Equal(0, buf[at - 1]);
            }
        }
        finally
        {
            NativeMemory.AlignedFree(buf);
        }
    }

    // (module (memory 1) (func (export "f") (param i32 i64) (result i64)
    //   (i64.store offset=1 (local.get 0) (local.get 1))
    //   (i64.add (i64.load offset=1 (local.get 0)) (i64.load8_u (local.get 0)))))
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x07, 0x01, 0x60, 0x02, 0x7f, 0x7e, 0x01,
        0x7e, 0x03, 0x02, 0x01, 0x00, 0x05, 0x03, 0x01, 0x00, 0x01, 0x07, 0x05, 0x01, 0x01, 0x66, 0x00,
        0x00, 0x0a, 0x16, 0x01, 0x14, 0x00, 0x20, 0x00, 0x20, 0x01, 0x37, 0x03, 0x01, 0x20, 0x00, 0x29,
        0x03, 0x01, 0x20, 0x00, 0x31, 0x00, 0x00, 0x7c, 0x0b,
    ];

    [Fact]
    public void OrderedMemoryRoutesPlainAccesses()
    {
        string plain = Source(false), ordered = Source(true);
        Assert.DoesNotContain("Ordered.", plain);
        Assert.Contains("*(long*)", plain);
        Assert.Contains("Ordered.Store((long*)", ordered);
        Assert.Contains("Ordered.Load((byte*)", ordered);
        Assert.DoesNotContain("*(long*)", ordered);
        // Misaligned (offset 1): the plain store, then the load reads it back.
        var asm = Harness.CSharpCompiler.Compile("ordered_" + Guid.NewGuid().ToString("N")[..8], Translate(true).Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("O.M", throwOnError: true)!;
        object inst = Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
        var f = type.GetMethods().First(m => m.GetCustomAttributes(typeof(WasmExportAttribute), false).Length > 0);
        Assert.Equal(0x1122334455667788L, (long)f.Invoke(inst, [8, 0x1122334455667788L])!);
    }

    private static string Source(bool ordered) => string.Concat(Translate(ordered).Sources.Values);

    private static TranslationResult Translate(bool ordered) =>
        ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "O", ClassName = "M", OrderedMemory = ordered });
}
