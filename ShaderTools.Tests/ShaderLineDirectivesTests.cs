using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class ShaderLineDirectivesTests
{
    [Theory]
    [InlineData("#line DEST INDEX")]
    [InlineData("  # line /* generated */ 444 9 // 🌊")]
    [InlineData("#line 444 \\\r\n 9")]
    [InlineData("#line 4\\\n44 9")]
    [InlineData("#line 444 \"lighting.glsl\"")]
    public void ProbePreservesTheExactLayoutOfTheProgram(string directive)
    {
        const string prefix = "#version 460 core\r\n#define DEST 444\n#define INDEX 9\r\n";
        const string suffix = "\n// __LINE__ and ##\r\nvoid main(){float v=broken;}\n";
        var source = prefix + directive + suffix;
        var spaces = new string(directive.Select(c => c is '\r' or '\n' ? c : ' ').ToArray());
        Assert.Equal(prefix + spaces + suffix, ShaderLineDirectives.PhysicalProbe(source));
    }

    [Fact]
    public void ProbeRequiresCheckedIncludes()
    {
        const string text = "#include \"common.glsl\"\r\n#line 12\nfloat v;";
        Assert.Null(ShaderLineDirectives.PhysicalProbe(text));
        Assert.Equal("#include \"common.glsl\"\r\n        \nfloat v;",
            ShaderLineDirectives.PhysicalProbe(text, allowIncludes: true));
    }

    [Theory]
    [InlineData("const int n = __LINE__;")]
    [InlineData("#if __FILE__ == 1")]
    [InlineData("#define JOIN(x,y) x##y")]
    [InlineData("int n=__LI\\\r\nNE__;")]
    [InlineData("#define JOIN(x,y) x#\\\n#y")]
    public void ProbeCannotChangeObservablePreprocessorValues(string use)
    {
        Assert.True(ShaderLineDirectives.ObservesLineNumbers(use));
        Assert.Null(ShaderLineDirectives.PhysicalProbe("#line 10\n" + use, allowIncludes: true));
    }

    [Theory]
    [InlineData("/* __FILE__\n ## */ int n; // __LINE__")]
    [InlineData("#include \"__FILE__.glsl\"")]
    [InlineData("int MY__LINE__SUFFIX;")]
    public void IgnoresNonTokens(string use) => Assert.False(ShaderLineDirectives.ObservesLineNumbers(use));

    [Theory]
    [InlineData("#define START 40\n#undef START\n#line START")]
    [InlineData("#line 44 /*\ncontinue comment */")]
    [InlineData("/* comment\n*/ #line 44")]
    [InlineData("// #line 44")]
    [InlineData("#line 40 \\  \n9")]
    [InlineData("// hidden \\\n#line 40")]
    [InlineData("#line 40 // continued \\\nfloat f;")]
    public void RejectsUnsafeMasks(string source) => Assert.Null(ShaderLineDirectives.PhysicalProbe(source));

    [Theory]
    [InlineData("#version 460\r\n#line 444 9\r\nconst int k=__FILE__;\nvoid main(){\n float f=broken;\n}", 445, 4)]
    [InlineData("#line 444\n#if __LINE__ != 444\n#error unexpected\n#endif\nvoid main(){\n float f=broken;\n}", 447, 5)]
    [InlineData("#line 444 9\n#include \"file.glsl\"\nfloat f=broken;", 444, 2)]
    [InlineData("#line 20 \\\n4\n#define JOIN(x,y) x##y\nfloat f=broken;", 20, 3)]
    [InlineData("#version 150\n#line 112\nfloat f=broken;", 112, 2)]
    [InlineData("#version 100\n#line 112\nfloat f=broken;", 111, 2)]
    [InlineData("#version 330 core\n#line 112\nfloat f=broken;", 111, 2)]
    [InlineData("one\rtwo\rthree", 2, 2)]
    [InlineData("#line 444 9\nfloat a;\n#line 444 8\nfloat b;\nfloat c;\nfloat d;", 445, 5)]
    public void InvertsAUniqueLogicalLineWithoutRecompiling(string text, int logical, int physical)
    {
        Assert.True(ShaderLineDirectives.TryMapLogicalLine(text, logical, out int actual));
        Assert.Equal(physical, actual);
    }

    [Theory]
    [InlineData("#line 444 9\nfloat a;\n#line 444 8\nfloat b;", 443)]
    [InlineData("#if MODE\n#line 444\n#endif\nfloat f;", 444)]
    [InlineData("#line DEST\nfloat f;", 3)]
    [InlineData("#line 0\nfloat f;", 0)]
    [InlineData("#line 030 9\nfloat f;", 29)]
    [InlineData("#line 99999999999999999\nfloat f;", 2)]
    [InlineData("#line 44 /*\ncontinued */\nfloat f;", 43)]
    [InlineData("// hidden \\\r\n#line 44\nfloat f;", 43)]
    [InlineData("#line 44 // continued \\\nfloat f;", 43)]
    [InlineData("#line 40 \\  \n9\nfloat f;", 39)]
    [InlineData("one\ntwo", 2)]
    [InlineData("one\ntwo", -1)]
    public void RefusesAmbiguousOrUnrepresentableLines(string source, int logical)
    {
        Assert.False(ShaderLineDirectives.TryMapLogicalLine(source, logical, out int actual));
        Assert.Equal(-1, actual);
    }

    [Fact]
    public void ReusesSegmentsAndKeepsAllOriginsInProgramOrder()
    {
        var lines = ShaderLineDirectives.LogicalLines("#line 444 9\nfloat a;\n#line 444 8\nfloat b;\nfloat c;");
        Assert.NotNull(lines);
        Assert.Equal([1, 3], lines(443));
        Assert.Equal([4], lines(444));
        Assert.Empty(lines(-1));
        Assert.Empty(lines(442));
        Assert.Empty(lines(445));
        Assert.Equal([1, 3], lines(443));
    }

    [Fact]
    public void IncludeInheritsTheStagesVersion()
    {
        int? version = ShaderLineDirectives.Version("/* #version 330 */\n#version 150 core\nvoid main(){}");
        Assert.Equal(150, version);
        var lines = ShaderLineDirectives.LogicalLines("#line 12 3\nfloat a;", version);
        Assert.NotNull(lines);
        Assert.Equal([1], lines(12));
        Assert.Empty(lines(11));
    }
}
