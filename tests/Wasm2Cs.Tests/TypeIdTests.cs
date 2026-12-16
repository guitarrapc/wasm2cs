using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

public class TypeIdTests
{
    [Theory]
    [InlineData("_")]
    [InlineData("_i")]
    [InlineData("i_")]
    [InlineData("ll_l")]
    [InlineData("llll_l")]
    [InlineData("ilfdvrxe_")]
    [InlineData("_lll")]
    [InlineData("lllll_lll")]
    [InlineData("lllllllll_")]
    [InlineData("_llll")]
    public void GeneratedConstantsMatchTheRegistry(string signature)
    {
        int code = ModuleEmitter.TypeIdCode(signature);
        Assert.Equal(TypeRegistry.Encode(signature), code);
        if (code != 0) Assert.Equal(code, TypeRegistry.Get(signature));
        else Assert.True(TypeRegistry.Get(signature) < 0);
        Assert.Equal(TypeRegistry.Get(signature), TypeRegistry.Get(signature));
    }

    [Fact]
    public void FixedIdsAreDistinct()
    {
        string[] sigs = ["_", "i_", "_i", "ii_", "i_i", "_ii", "l_", "il_", "li_", "ll_l", "lll_", "_lll", "il_l", "li_l"];
        Assert.Equal(sigs.Length, sigs.Select(TypeRegistry.Get).Distinct().Count());
    }
}
