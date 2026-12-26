using System.Net;
using KryonDesk.Core.Agent;
using KryonDesk.Core.Markdown;
using KryonDesk.Core.SystemServices;
using Xunit;

namespace KryonDesk.Core.Tests;

public sealed class ArchitectureAndTableLayoutTests
{
    private sealed class TrackingDisposable(Action? onDispose = null, bool throwOnDispose = false) : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            onDispose?.Invoke();
            if (throwOnDispose)
            {
                throw new InvalidOperationException("Simulated dispose error");
            }
        }
    }

    private sealed class DelayedMockHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void MarkdownTableLayout_FourColumnVerificationTable_FitsChatViewportWithoutHorizontalScroll()
    {
        var md = """
                 | # | Temuan | Status | Catatan Verifikasi |
                 |---|---|---|---|
                 | 1 | `MainWindowViewModel` God Class (~5620 baris) | **Valid (lebih besar)** | [MainWindowViewModel.cs](file:///C:/EnvStackUI/www/apps_build/KryonDesk/src/KryonDesk.App/ViewModels/MainWindowViewModel.cs) saja 5.619 baris; total dengan 6 partial mencapai 9.073 baris. |
                 | 2 | Chat message list tanpa virtualisasi | **Valid (trade-off disengaja)** | [ChatView.axaml](file:///C:/EnvStackUI/www/apps_build/KryonDesk/src/KryonDesk.App/Views/ChatView.axaml#L55-L62) memakai ItemsControl + StackPanel. |
                 """;

        var blocks = MarkdownParser.ParseBlocks(md);
        var table = Assert.Single(blocks, b => b.Kind == MdBlockKind.Table);

        var plan = MarkdownTableLayoutHelper.ComputePlan(table);

        Assert.Equal(4, plan.Columns.Count);
        Assert.True(plan.Columns[0].IsAuto);
        Assert.False(plan.Columns[3].IsAuto);
        // Harus muat di lebar chat canvas normal (~756px) agar teks kolom Catatan Verifikasi wrap tanpa terpotong
        Assert.False(plan.NeedsHorizontalScroll(756.0));
        Assert.Equal(756.0, plan.ResolveTargetWidth(756.0));
    }

    [Fact]
    public void MarkdownTableLayout_ManyWideColumns_EnablesHorizontalScrollAtMinTableWidth()
    {
        var md = """
                 | Col 1 | Col 2 | Col 3 | Col 4 | Col 5 | Col 6 | Col 7 | Col 8 |
                 |---|---|---|---|---|---|---|---|
                 | Alpha long content value | Beta long content value | Gamma long content value | Delta long content value | Epsilon long content value | Zeta long content value | Eta long content value | Theta long content value |
                 """;

        var blocks = MarkdownParser.ParseBlocks(md);
        var table = Assert.Single(blocks, b => b.Kind == MdBlockKind.Table);

        var plan = MarkdownTableLayoutHelper.ComputePlan(table);

        Assert.Equal(8, plan.Columns.Count);
        Assert.True(plan.MinTableWidth > 756.0);
        Assert.True(plan.NeedsHorizontalScroll(756.0));
        Assert.Equal(plan.MinTableWidth, plan.ResolveTargetWidth(756.0));
    }

    [Fact]
    public void MarkdownTableLayout_AllShortColumns_PromotesLastColumnToStar()
    {
        var md = """
                 | # | A | B |
                 |---|---|---|
                 | 1 | x | y |
                 """;

        var blocks = MarkdownParser.ParseBlocks(md);
        var table = Assert.Single(blocks, b => b.Kind == MdBlockKind.Table);

        var plan = MarkdownTableLayoutHelper.ComputePlan(table);

        Assert.Equal(3, plan.Columns.Count);
        Assert.Contains(plan.Columns, c => !c.IsAuto);
    }

    [Fact]
    public void MarkdownTableLayout_EmptyTable_ReturnsZeroWidthPlan()
    {
        var empty = new MdBlock { Kind = MdBlockKind.Table };
        var plan = MarkdownTableLayoutHelper.ComputePlan(empty);

        Assert.Empty(plan.Columns);
        Assert.Equal(0, plan.MinTableWidth);
        Assert.False(plan.NeedsHorizontalScroll(756.0));
    }

    [Fact]
    public void SharedHttpClientFactory_UsesInfiniteTimeoutAndUserAgent()
    {
        var sharedA = SharedHttpClientFactory.Shared;
        var sharedB = SharedHttpClientFactory.Shared;

        Assert.Same(sharedA, sharedB);
        Assert.Equal(Timeout.InfiniteTimeSpan, sharedA.Timeout);
        Assert.Contains(sharedA.DefaultRequestHeaders.UserAgent, ua => ua.Product?.Name == "KryonDesk");
    }

    [Fact]
    public async Task SharedHttpClientFactory_RespectsPerCallCancellationTimeout()
    {
        using var handler = new DelayedMockHandler(TimeSpan.FromSeconds(5));
        using var client = SharedHttpClientFactory.CreateClient(innerHandler: handler);
        using var perCallCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetAsync("https://example.test/ping", perCallCts.Token));
    }

    [Fact]
    public void ClearAndDispose_DetachesItemsBeforeDisposingAndHandlesErrors()
    {
        var list = new List<TrackingDisposable>();
        var listCountAtDispose = new List<int>();

        var first = new TrackingDisposable(() => listCountAtDispose.Add(list.Count), throwOnDispose: true);
        var second = new TrackingDisposable(() => listCountAtDispose.Add(list.Count));
        var third = new TrackingDisposable(() => listCountAtDispose.Add(list.Count));
        list.AddRange([first, second, third]);

        var disposedOk = ChatMessageWindowHelper.ClearAndDispose(list);

        Assert.Empty(list);
        Assert.Equal(2, disposedOk);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.Equal(1, third.DisposeCount);
        // Semua item wajib melihat koleksi sudah kosong saat Dispose dipanggil (aman untuk Avalonia Image binding)
        Assert.All(listCountAtDispose, count => Assert.Equal(0, count));
    }

    [Fact]
    public void RemoveLeadingAndDispose_DisposesOnlyEvictedLeadingItems()
    {
        var items = new List<TrackingDisposable>
        {
            new(),
            new(),
            new(),
            new()
        };

        var disposed = ChatMessageWindowHelper.RemoveLeadingAndDispose(items, 2);

        Assert.Equal(2, disposed);
        Assert.Equal(2, items.Count);
        Assert.All(items, remaining => Assert.Equal(0, remaining.DisposeCount));
    }
}
