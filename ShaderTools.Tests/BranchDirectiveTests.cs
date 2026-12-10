using ShaderTools.Core.Preprocessing;
using Xunit;

namespace ShaderTools.Tests;

public sealed class BranchDirectiveTests
{
    [Theory]
    [InlineData("#if defined(FOG) && QUALITY >= 2")]
    [InlineData("  # ifdef DEBUG_COLOR // цвет 🌤")]
    [InlineData("#ifndef DISABLED")]
    [InlineData("#elif defined(ALT)")]
    [InlineData("#elifdef FEATURE")]
    [InlineData("#elifndef FEATURE")]
    [InlineData("#else")]
    public void AnyColumnSelectsTheSameBranch(string directive)
    {
        string source = directive + "\r\n#if INNER\r\n#endif\r\n#endif";
        foreach (var column in new[] { 0, directive.Length / 2, directive.Length })
        {
            Assert.Equal((0, directive.Length), ShaderDirectives.BranchPosition(source, 0, column));
        }
        Assert.Equal((1, 9), ShaderDirectives.BranchPosition(source, 1, 2));
    }

    [Fact]
    public void ContinuedConditionResolvesToItsFinalLine()
    {
        const string last = "    QUALITY >= 2";
        const string source = "#version 450\r\n#if defined(FOG) && \\\r\n" + last + "\r\n#endif";
        Assert.Equal((2, last.Length), ShaderDirectives.BranchPosition(source, 1, 0));
        Assert.Equal((2, last.Length), ShaderDirectives.BranchPosition(source, 2, 4));
    }

    [Fact]
    public void CommentsOtherDirectivesAndBodyKeepTheCaret()
    {
        string[] lines = ["/*", "#if COMMENT", "*/", "// #ifdef FOO", "#define NAME X", "color = vec4(1);", "#endif"];
        string source = string.Join("\n", lines);
        for (int line = 0; line < lines.Length; line++)
        {
            Assert.Equal((line, 1), ShaderDirectives.BranchPosition(source, line, 1));
        }
    }
}
