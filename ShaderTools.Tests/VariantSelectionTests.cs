using Newtonsoft.Json.Linq;
using ShaderTools.Core.Configuration;
using Xunit;

namespace ShaderTools.Tests;

public sealed class VariantSelectionTests
{
    private static BranchPlan Plan(ShaderVariant? active = null, string define = "FOG") =>
        BranchPlan.Create(Path.GetFullPath("sample.frag"), 7,
            new JArray(new JObject { ["name"] = define, ["value"] = "1" }), new JObject(), active, []);

    [Fact]
    public void InactiveLinesRespectExclusiveEndAndIgnoreUnrelatedDiagnostics()
    {
        var result = JObject.Parse("""
            {"kind":"full","items":[
              {"severity":1,"range":{"start":{"line":1},"end":{"line":10}}},
              {"tags":[1],"range":{"start":{"line":4,"character":0},"end":{"line":7,"character":0}}}
            ]}
            """);
        Assert.False(VariantSelection.IsInactive(result, 3));
        Assert.True(VariantSelection.IsInactive(result, 4));
        Assert.True(VariantSelection.IsInactive(result, 6));
        Assert.False(VariantSelection.IsInactive(result, 7));
        result["items"]![1]!["range"]!["end"]!["character"] = 2;
        Assert.True(VariantSelection.IsInactive(result, 7));
        Assert.Throws<InvalidOperationException>(() => VariantSelection.IsInactive(new JObject(), 7));
    }

    [Fact]
    public async Task ChainedBranchesKeepTheOriginalRestoreTarget()
    {
        var initial = new VariantSelection(null);
        var sent = new List<ShaderVariant?>();
        var checks = new Queue<bool>([true, false, true, false]);
        Task Send(ShaderVariant? value) { sent.Add(value); return Task.CompletedTask; }
        Task<bool> Check(CancellationToken _) => Task.FromResult(checks.Dequeue());

        var first = await initial.TryBranchAsync(Plan(), Send, Check, default);
        var second = await first.TryBranchAsync(Plan(first.Active, "LIGHTS"), Send, Check, default);

        Assert.Same(initial, second.Previous);
        Assert.True(second.IsTemporary);
        Assert.Equal([first.Active, second.Active], sent);
        Assert.Equal("1", second.Active!.Defines["FOG"]);
        Assert.Equal("1", second.Active.Defines["LIGHTS"]);
        Assert.Null(initial.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureOrCancellationRestoresTheExactPreviousVariant(bool cancel)
    {
        var initial = new VariantSelection(Plan().Candidate);
        var sent = new List<ShaderVariant?>();
        using var cancellation = new CancellationTokenSource();
        Task Send(ShaderVariant? value)
        {
            sent.Add(value);
            if (cancel) { cancellation.Cancel(); }
            return Task.CompletedTask;
        }
        Task<bool> Check(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }
        var plan = Plan(initial.Active, "LIGHTS");
        Task Apply() => initial.TryBranchAsync(plan, Send, Check, cancellation.Token);
        if (cancel) { await Assert.ThrowsAnyAsync<OperationCanceledException>(Apply); }
        else { await Assert.ThrowsAsync<InvalidOperationException>(Apply); }
        Assert.Equal([plan.Candidate, initial.Active], sent);
    }

    [Fact]
    public async Task AlreadyActiveLineDoesNotSendAnything()
    {
        var initial = new VariantSelection(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => initial.TryBranchAsync(Plan(),
            _ => throw new Xunit.Sdk.XunitException("Unexpected variant change"), _ => Task.FromResult(false), default));
    }
}
