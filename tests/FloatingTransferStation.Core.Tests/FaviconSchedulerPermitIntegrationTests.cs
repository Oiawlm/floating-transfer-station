using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FloatingTransferStation.Services;

namespace FloatingTransferStation.Core.Tests;

/// <summary>
/// 客户端 × 调度器的许可交接闭环（批次 2026-11-16 剪贴板锁死事故 E3）：宿主形态与生产
/// <c>LauncherIconService.FetchUrlIconAsync</c> 同构——宿主取得首个执行资格并以作用域守卫
/// 持有，客户端接管同一许可（同源复用、跨 origin 换取新许可）并在 finally 释放。修复前
/// 这套交接每次抓取都多释放一次：成功/失败路径抛 SemaphoreFullException，条目预算耗尽时
/// 该异常还会替换掉 OperationCanceledException（宿主据此记负缓存的分支走不到）。
/// </summary>
[TestClass]
public sealed class FaviconSchedulerPermitIntegrationTests
{
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan WorkerBudget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task HostStyleGuard_SameOriginFetchReleasesPermitExactlyOnce()
    {
        var handler = new StubHandler();
        handler.Route("https://example.com/favicon.ico", () => Responses.Image(Png96()));
        using var client = new FaviconClient(handler);
        using var scheduler = new FaviconFetchScheduler();
        client.OriginPermitFactory = scheduler.AcquireAsync;

        var result = await FetchHostStyleAsync(client, scheduler, "https://example.com/", CancellationToken.None);

        Assert.IsNotNull(result.Candidate, "同源根图标应抓取成功。");
        Assert.AreEqual(FaviconFailureKind.None, result.Failure);
        await FaviconFetchSchedulerTests.AssertOriginCapacityIntactAsync(scheduler, new Uri("https://example.com/"));
        await FaviconFetchSchedulerTests.AssertGlobalCapacityIntactAsync(scheduler, "same-origin");
    }

    [TestMethod]
    public async Task HostStyleGuard_BudgetExhaustionSurfacesAsCancellation()
    {
        // 条目预算耗尽必须以 OperationCanceledException 到达宿主——宿主凭它记负缓存防抖。
        var handler = new StubHandler();
        handler.Route("https://slow.example/favicon.ico", Responses.NotFound);
        handler.Hang("https://slow.example/");
        using var client = new FaviconClient(handler);
        using var scheduler = new FaviconFetchScheduler();
        client.OriginPermitFactory = scheduler.AcquireAsync;
        using var budget = new CancellationTokenSource();

        var fetch = FetchHostStyleAsync(client, scheduler, "https://slow.example/", budget.Token);
        await handler.WaitForArrivalAsync("https://slow.example/");
        await budget.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => fetch.WaitAsync(Promptly));
        await FaviconFetchSchedulerTests.AssertOriginCapacityIntactAsync(scheduler, new Uri("https://slow.example/"));
    }

    [TestMethod]
    public async Task HostStyleGuard_CrossOriginUpgradeSwapsPermitAndReleasesExactlyOnce()
    {
        // 同主机 http→https 升级：客户端在跳界处释放首个许可、经工厂取得新许可，finally
        // 释放新许可；宿主作用域出口再释放首个许可一次——两个许可各恰好归还一次。
        var handler = new StubHandler();
        handler.Route(
            "http://upgrade.example/favicon.ico",
            () => Responses.Redirect("https://upgrade.example/favicon.ico"));
        handler.Route("https://upgrade.example/favicon.ico", () => Responses.Image(Png96()));
        using var client = new FaviconClient(handler);
        using var scheduler = new FaviconFetchScheduler();
        client.OriginPermitFactory = scheduler.AcquireAsync;

        var result = await FetchHostStyleAsync(client, scheduler, "http://upgrade.example/", CancellationToken.None);

        Assert.IsNotNull(result.Candidate, "升级后的 https 根图标应抓取成功。");
        await FaviconFetchSchedulerTests.AssertOriginCapacityIntactAsync(scheduler, new Uri("http://upgrade.example/"));
        await FaviconFetchSchedulerTests.AssertOriginCapacityIntactAsync(scheduler, new Uri("https://upgrade.example/"));
        await FaviconFetchSchedulerTests.AssertGlobalCapacityIntactAsync(scheduler, "cross-origin");
    }

    [TestMethod]
    public async Task HostStyleGuard_LadderExhaustedReturnsFailureWithoutFault()
    {
        var handler = new StubHandler();
        using var client = new FaviconClient(handler);
        using var scheduler = new FaviconFetchScheduler();
        client.OriginPermitFactory = scheduler.AcquireAsync;

        var result = await FetchHostStyleAsync(client, scheduler, "https://empty.example/", CancellationToken.None);

        Assert.IsNull(result.Candidate, "全部 404 时不得产出候选。");
        Assert.AreEqual(FaviconFailureKind.Exhausted, result.Failure, "阶梯走完无候选＝Exhausted，而非异常。");
        await FaviconFetchSchedulerTests.AssertGlobalCapacityIntactAsync(scheduler, "exhausted");
    }

    [TestMethod]
    public async Task HostStyleGuard_ConcurrentFetchesKeepExactlyOnceSemantics()
    {
        // 24 个并发抓取打 6 个 origin（一半有图标、一半全 404）：双重释放落在并发场合，
        // 旧实现不抛而偷放行——只有事后核对容量才能抓到。
        const int originCount = 6;
        var handler = new StubHandler();
        for (var index = 0; index < originCount; index++)
        {
            if (index % 2 == 0)
            {
                handler.Route($"https://host{index}.example/favicon.ico", () => Responses.Image(Png96()));
            }
        }

        using var client = new FaviconClient(handler);
        using var scheduler = new FaviconFetchScheduler();
        client.OriginPermitFactory = scheduler.AcquireAsync;

        var fetches = Enumerable.Range(0, 24)
            .Select(index => FetchHostStyleAsync(client, scheduler, $"https://host{index % originCount}.example/", CancellationToken.None))
            .ToArray();
        var results = await Task.WhenAll(fetches).WaitAsync(WorkerBudget);

        Assert.AreEqual(24, results.Length);
        Assert.IsTrue(results.All(result => result.Candidate is not null || result.Failure == FaviconFailureKind.Exhausted));
        for (var index = 0; index < originCount; index++)
        {
            await FaviconFetchSchedulerTests.AssertOriginCapacityIntactAsync(scheduler, new Uri($"https://host{index}.example/"));
        }

        await FaviconFetchSchedulerTests.AssertGlobalCapacityIntactAsync(scheduler, "concurrent");
    }

    /// <summary>宿主形态（生产 LauncherIconService.FetchUrlIconAsync 同构）：宿主取得首个执行
    /// 资格并以作用域守卫持有；客户端接管同一许可并在 finally 释放。</summary>
    private static async Task<FaviconFetchResult> FetchHostStyleAsync(
        FaviconClient client,
        FaviconFetchScheduler scheduler,
        string pageUrl,
        CancellationToken entryBudget)
    {
        var page = new Uri(pageUrl);
        var origin = new Uri($"{page.Scheme}://{page.IdnHost}:{page.Port}/");
        var heldPermit = await scheduler.AcquireAsync(origin, CancellationToken.None);
        await using (heldPermit.ConfigureAwait(false))
        {
            return await client.FetchPageIconAsync(pageUrl, entryBudget, heldPermit).ConfigureAwait(false);
        }
    }

    private static byte[] Png96() => Png(96, 96);

    /// <summary>最小合法 PNG（仅头部参与候选判定，与 FaviconClientTests 同构）。</summary>
    private static byte[] Png(int width, int height)
    {
        var chunk = new List<byte>();
        chunk.AddRange(new byte[] { 0, 0, 0, 13 });
        chunk.AddRange(Encoding.ASCII.GetBytes("IHDR"));
        chunk.AddRange([
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0
        ]);
        chunk.AddRange(new byte[] { 0, 0, 0, 0 });
        return [
            .. new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
            .. chunk,
            .. new byte[] { 0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 }
        ];
    }

    private static class Responses
    {
        public static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };

        public static HttpResponseMessage Image(byte[] bytes)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            response.Content.Headers.ContentType = new("image/png");
            return response;
        }

        public static HttpResponseMessage Redirect(string location)
        {
            var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Content = new ByteArrayContent([]) };
            response.Headers.Location = new Uri(location);
            return response;
        }
    }

    /// <summary>线程安全桩：每次请求产出新响应对象；Hang 路由挂起到令牌取消并登记到达。</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> _routes =
            new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, TaskCompletionSource> _arrivals = new(StringComparer.Ordinal);

        public void Route(string url, Func<HttpResponseMessage> make) =>
            _routes[url] = _ => Task.FromResult(make());

        public void Hang(string url) =>
            _routes[url] = async cancellationToken =>
            {
                Arrival(url).TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return Responses.NotFound();
            };

        public Task WaitForArrivalAsync(string url) => Arrival(url).Task.WaitAsync(Promptly);

        private TaskCompletionSource Arrival(string url) =>
            _arrivals.GetOrAdd(url, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            return _routes.TryGetValue(url, out var route)
                ? route(cancellationToken)
                : Task.FromResult(Responses.NotFound());
        }
    }
}
