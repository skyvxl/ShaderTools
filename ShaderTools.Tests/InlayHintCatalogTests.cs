using Newtonsoft.Json.Linq;
using ShaderTools.Core.Editor;
using Xunit;

namespace ShaderTools.Tests;

public sealed class InlayHintCatalogTests
{
    private static JToken Completion(string declaration) => new JArray(
        new JObject { ["documentation"] = "```glsl\n" + declaration + "\n```" });

    private static Task<IReadOnlyList<ParameterHint>> EmptyHints() =>
        Task.FromResult<IReadOnlyList<ParameterHint>>([]);

    [Fact]
    public async Task StartsBothRequestsAndPublishesServerLabelsBeforeTheCatalogCompletes()
    {
        var cache = new InlayHintCache();
        cache.Clear(1, "f(1, 2");
        var hints = new TaskCompletionSource<IReadOnlyList<ParameterHint>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<JToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPaint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool requested = false;
        int paints = 0;
        var refresh = cache.Catalog.RefreshAsync(() => hints.Task, () =>
        {
            requested = true;
            return completion.Task;
        }, (labels, catalog) =>
        {
            cache.ReplaceCurrent(labels, catalog);
            paints++;
            firstPaint.TrySetResult();
        }, CancellationToken.None);

        Assert.True(requested);
        var first = new ParameterHint(0, 2, "server:", false, true);
        hints.SetResult([first]);
        await firstPaint.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(refresh.IsCompleted);
        Assert.Same(first, Assert.Single(cache.Hints));

        completion.SetResult(Completion("float f(float x, float y);"));
        await refresh;
        Assert.Equal(2, paints);
        Assert.Same(first, cache.Hints[0]);
        Assert.Equal("y:", cache.Hints[1].Label);
        cache.ApplyEdits(1, 2, [new(5, 1, "")], "f(1, ");
        Assert.Same(first.Identity, Assert.Single(cache.Hints).Identity);
        cache.ApplyEdits(2, 3, [new(5, 0, "4")], "f(1, 4");
        Assert.Equal("y:", cache.Hints[1].Label);
    }

    [Fact]
    public async Task CompletionAlreadyAvailableNeedsOnlyOnePublicationAndReusesParsedSignatures()
    {
        var cache = new InlayHintCache();
        cache.Clear(1, "f(1");
        int paints = 0;
        Task Load() => cache.Catalog.RefreshAsync(EmptyHints,
            () => Task.FromResult(Completion("float f(float a);")),
            (labels, catalog) =>
            {
                cache.ReplaceCurrent(labels, catalog);
                paints++;
            }, CancellationToken.None);

        await Load();
        var original = cache.Catalog;
        var hint = Assert.Single(cache.Hints);
        await Load();
        Assert.Same(original, cache.Catalog);
        Assert.Same(hint, Assert.Single(cache.Hints));
        Assert.Equal(2, paints);
    }

    [Fact]
    public async Task ReloadAfterHeaderEditUpdatesIncompleteCallsAndDropsDeletedParameters()
    {
        var cache = new InlayHintCache();
        cache.Clear(1, "f(1, 2");
        Task Load(string declaration) => cache.Catalog.RefreshAsync(EmptyHints,
            () => Task.FromResult(Completion(declaration)),
            (labels, catalog) => cache.ReplaceCurrent(labels, catalog), CancellationToken.None);
        await Load("float f(float old, float y);");
        var second = cache.Hints[1];
        await Load("float f(float renamed, float y);");
        Assert.Equal("renamed:", cache.Hints[0].Label);
        Assert.Same(second, cache.Hints[1]);
        await Load("float g(float unrelated);");
        Assert.Empty(cache.Hints);
    }

    [Fact]
    public async Task UnrelatedCatalogChangesPreserveKnownLabelsOnIncompleteOverloadedCalls()
    {
        var cache = new InlayHintCache();
        const string overloads = "float f(float x);\nfloat f(int i);";
        cache.SetExternalSignatures([overloads]);
        var known = new ParameterHint(0, 2, "i:", false, true);
        cache.Replace(1, [known], "f(1");
        await cache.Catalog.RefreshAsync(EmptyHints,
            () => Task.FromResult(Completion(overloads + "\nfloat g(float unrelated);")),
            (labels, catalog) => cache.ReplaceCurrent(labels, catalog), CancellationToken.None);
        Assert.Same(known, Assert.Single(cache.Hints));
    }

    [Fact]
    public async Task FailedCompletionKeepsExistingSignaturesAndStillPublishesServerHints()
    {
        var cache = new InlayHintCache();
        cache.Clear(1, "f(1, 2");
        cache.SetExternalSignatures(["float f(float a, float b);"]);
        var previous = cache.Catalog;
        await cache.Catalog.RefreshAsync(
            () => Task.FromResult<IReadOnlyList<ParameterHint>>([new(0, 2, "authoritative:", false, true)]),
            () => throw new InvalidOperationException("Server stopped"),
            (labels, catalog) => cache.ReplaceCurrent(labels, catalog), CancellationToken.None);

        Assert.Same(previous, cache.Catalog);
        Assert.Equal(new[] { "authoritative:", "b:" }, cache.Hints.Select(h => h.Label));
    }

    [Fact]
    public async Task CanceledRefreshCannotPublishLateCatalogEvenIfCompletionIgnoresCancellation()
    {
        var cache = new InlayHintCache();
        cache.Clear(1, "f(1");
        var slow = new TaskCompletionSource<JToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var old = cache.Catalog.RefreshAsync(EmptyHints, () => slow.Task,
            (labels, catalog) => cache.ReplaceCurrent(labels, catalog), cts.Token);
        cts.Cancel();
        await cache.Catalog.RefreshAsync(EmptyHints, () => Task.FromResult(Completion("float f(float newName);")),
            (labels, catalog) => cache.ReplaceCurrent(labels, catalog), CancellationToken.None);
        slow.SetResult(Completion("float f(float stale);"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        Assert.Equal("newName:", Assert.Single(cache.Hints).Label);
    }
}
