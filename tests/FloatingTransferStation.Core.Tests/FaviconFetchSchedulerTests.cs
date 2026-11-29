using FloatingTransferStation.Services;

namespace FloatingTransferStation.Core.Tests;

/// <summary>
/// FaviconFetchScheduler 许可语义锁定（批次 2026-11-16 剪贴板锁死事故 E3）：释放恰好一次
/// 是许可自身的性质——首个许可同时受宿主作用域守卫与客户端 finally 守卫（双重守卫是
/// 防泄漏的结构，不是缺陷），任何一方先释放即生效、另一方为空操作。修复前许可非幂等：
/// 第二次释放无并发时抛 SemaphoreFullException，有并发时不抛而偷放行留下幻影槽位，
/// 之后无辜任务的正常释放反抛、该 origin 许可永不归还。
/// 停机（Dispose）＝停止接纳新获取＋唤醒全部等待者（取消语义）＋在途许可照常释放，
/// 不销毁信号量，ObjectDisposedException 无从产生。全部断言走公开行为（不触内部状态）。
/// </summary>
[TestClass]
public sealed class FaviconFetchSchedulerTests
{
    /// <summary>预期「应当取得」的等待上界：CI 慢机留足余量。</summary>
    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(5);

    /// <summary>并行压测单工人的总时限（100 轮里约两成含 5ms 取消窗）。</summary>
    private static readonly TimeSpan WorkerBudget = TimeSpan.FromSeconds(30);

    /// <summary>预期「应当排队」的观测窗：期限内完成即违反并发上限。</summary>
    private static readonly TimeSpan PendingObservation = TimeSpan.FromMilliseconds(100);

    private static Uri Origin(string host, string scheme = "https") => new($"{scheme}://{host}/");

    // ---- 恰好一次：双重释放 ----

    [TestMethod]
    public async Task Permit_SecondReleaseIsHarmless()
    {
        using var scheduler = new FaviconFetchScheduler();
        var origin = Origin("double.example");
        var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);

        await permit.DisposeAsync();
        await permit.DisposeAsync();

        await AssertOriginCapacityIntactAsync(scheduler, origin);
    }

    [TestMethod]
    public async Task Permit_ConcurrentReleasesReleaseExactlyOnce()
    {
        using var scheduler = new FaviconFetchScheduler();
        var origin = Origin("racy.example");
        var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);

        // 宿主作用域出口与客户端 finally 同时到达同一许可。
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => permit.DisposeAsync().AsTask()));

        await AssertOriginCapacityIntactAsync(scheduler, origin);
    }

    // ---- 恰好一次：压测（≥500 次获取/释放循环＋取消/异常注入）----

    [TestMethod]
    public async Task Scheduler_500SerialCyclesWithDoubleReleaseCancellationAndFaults_KeepsCapacities()
    {
        const int cycles = 500;
        using var scheduler = new FaviconFetchScheduler();
        var origins = Enumerable.Range(0, 6).Select(index => Origin($"serial{index}.example")).ToArray();
        var random = new Random(20261116);

        for (var cycle = 0; cycle < cycles; cycle++)
        {
            try
            {
                await RunCycleAsync(scheduler, origins[random.Next(origins.Length)], random);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Assert.Fail($"第 {cycle + 1} 轮出现 {exception.GetType().FullName}：{exception.Message}");
            }
        }

        await AssertGlobalCapacityIntactAsync(scheduler, "serial-check");
        foreach (var origin in origins)
        {
            await AssertOriginCapacityIntactAsync(scheduler, origin);
        }
    }

    [TestMethod]
    public async Task Scheduler_ConcurrentCyclesWithDoubleReleaseAndFaults_KeepsCapacities()
    {
        // 8 个并行工人 × 100 轮打同一组 origin：双重释放必然落在「他人持槽」的并发场合，
        // 正是旧实现不抛而偷放行（幻影槽位）的形态——只有事后核对容量才能抓到。
        using var scheduler = new FaviconFetchScheduler();
        var origins = Enumerable.Range(0, 6).Select(index => Origin($"parallel{index}.example")).ToArray();

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var random = new Random(1000 + worker);
            for (var cycle = 0; cycle < 100; cycle++)
            {
                await RunCycleAsync(scheduler, origins[random.Next(origins.Length)], random);
            }
        })).ToArray();

        var failures = new List<Exception>();
        foreach (var worker in workers)
        {
            try
            {
                await worker.WaitAsync(WorkerBudget);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failures.Add(exception);
            }
        }

        Assert.AreEqual(
            0,
            failures.Count,
            "并发压测不得出现任何非取消异常，实际：" +
            string.Join(" | ", failures.Select(failure => $"{failure.GetType().FullName}: {failure.Message}")));

        await AssertGlobalCapacityIntactAsync(scheduler, "parallel-check");
        foreach (var origin in origins)
        {
            await AssertOriginCapacityIntactAsync(scheduler, origin);
        }
    }

    /// <summary>
    /// 一轮获取/释放循环，按随机数注入五种形态：正常释放；双重守卫（作用域出口＋finally
    /// 各释放一次）；持许可期间抛异常（finally 释放）；预取消令牌（取不到许可，无事可
    /// 释放）；排队等待中被取消（origin 被他人占住）。注入的异常与取消都在轮内消化。
    /// </summary>
    private static async Task RunCycleAsync(FaviconFetchScheduler scheduler, Uri origin, Random random)
    {
        switch (random.Next(5))
        {
            case 0:
                {
                    var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);
                    await permit.DisposeAsync();
                    break;
                }

            case 1:
                {
                    var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);
                    await permit.DisposeAsync();
                    await permit.DisposeAsync();
                    break;
                }

            case 2:
                {
                    var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);
                    await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    {
                        try
                        {
                            throw new InvalidOperationException("持许可期间注入的异常。");
                        }
                        finally
                        {
                            await permit.DisposeAsync();
                            await permit.DisposeAsync();
                        }
                    });
                    break;
                }

            case 3:
                {
                    using var cancelled = new CancellationTokenSource();
                    await cancelled.CancelAsync();
                    await Assert.ThrowsAsync<OperationCanceledException>(
                        () => scheduler.AcquireAsync(origin, cancelled.Token));
                    break;
                }

            default:
                {
                    using var queued = new CancellationTokenSource();
                    var blocker = await scheduler.AcquireAsync(origin, CancellationToken.None);
                    try
                    {
                        var waiter = scheduler.AcquireAsync(origin, queued.Token);
                        await Task.Delay(5);
                        await queued.CancelAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter);
                    }
                    finally
                    {
                        await blocker.DisposeAsync();
                    }

                    break;
                }
        }
    }

    // ---- 停机（Dispose）与在途许可 ----

    [TestMethod]
    public async Task Dispose_InFlightPermitStillReleasesSafely()
    {
        var scheduler = new FaviconFetchScheduler();
        var permit = await scheduler.AcquireAsync(Origin("inflight.example"), CancellationToken.None);

        scheduler.Dispose();

        await permit.DisposeAsync();
        await permit.DisposeAsync();
    }

    [TestMethod]
    public async Task Dispose_WakesQueuedOriginWaiterWithCancellation()
    {
        var scheduler = new FaviconFetchScheduler();
        var origin = Origin("queued.example");
        var held = await scheduler.AcquireAsync(origin, CancellationToken.None);
        var waiter = scheduler.AcquireAsync(origin, CancellationToken.None);
        await AssertPendingAsync(waiter, "同 origin 第二个获取必须排队（每 origin 1）。");

        scheduler.Dispose();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(Promptly));
        await held.DisposeAsync();
    }

    [TestMethod]
    public async Task Dispose_WakesQueuedGlobalWaiterWithCancellation()
    {
        var scheduler = new FaviconFetchScheduler();
        var holders = new List<IAsyncDisposable>();
        for (var index = 0; index < FaviconFetchScheduler.GlobalConcurrency; index++)
        {
            holders.Add(await scheduler.AcquireAsync(Origin($"full{index}.example"), CancellationToken.None));
        }

        // 第五个：origin 空闲可取得，但全局 4 槽已满 → 停在全局等待上。
        var waiter = scheduler.AcquireAsync(Origin("fifth.example"), CancellationToken.None);
        await AssertPendingAsync(waiter, "全局 4 槽占满时第五个获取必须排队。");

        scheduler.Dispose();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(Promptly));
        foreach (var holder in holders)
        {
            await holder.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Dispose_RejectsLaterAcquiresWithCancellation()
    {
        var scheduler = new FaviconFetchScheduler();
        var usedOrigin = Origin("used.example");
        var permit = await scheduler.AcquireAsync(usedOrigin, CancellationToken.None);
        await permit.DisposeAsync();

        scheduler.Dispose();
        scheduler.Dispose();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => scheduler.AcquireAsync(Origin("late.example"), CancellationToken.None));
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => scheduler.AcquireAsync(usedOrigin, CancellationToken.None));
    }

    [TestMethod]
    public async Task Dispose_DuringConcurrentTrafficConvergesWithoutFaults()
    {
        var scheduler = new FaviconFetchScheduler();
        using var stopWorkers = new CancellationTokenSource();
        var origins = Enumerable.Range(0, 6).Select(index => Origin($"racing{index}.example")).ToArray();

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var random = new Random(2000 + worker);
            var granted = 0;
            while (!stopWorkers.IsCancellationRequested)
            {
                var origin = origins[random.Next(origins.Length)];
                try
                {
                    // 不带调用方令牌：停机后的取消只能来自调度器自身的停机信号。
                    var permit = await scheduler.AcquireAsync(origin, CancellationToken.None);
                    try
                    {
                        await Task.Yield();
                    }
                    finally
                    {
                        await permit.DisposeAsync();
                        await permit.DisposeAsync();
                    }

                    granted++;
                }
                catch (OperationCanceledException)
                {
                    // 停机唤醒的等待者：按取消语义收束，属预期。
                }
            }

            // 停机已生效：此后一次获取必须以取消语义结束（不是 ObjectDisposedException）。
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => scheduler.AcquireAsync(origins[random.Next(origins.Length)], CancellationToken.None));
            return granted;
        })).ToArray();

        await Task.Delay(150);
        scheduler.Dispose();
        await stopWorkers.CancelAsync();

        var outcomes = await Task.WhenAll(workers).WaitAsync(WorkerBudget);
        Assert.IsTrue(outcomes.Sum() > 0, "停机前的流量必须真实取得过许可（压测有效性的前提）。");
    }

    // ---- 公开语义零变化（锁定既有并发形状）----

    [TestMethod]
    public async Task Acquire_SameOriginIsSerializedToOneAtATime()
    {
        using var scheduler = new FaviconFetchScheduler();
        var origin = Origin("one.example");
        var first = await scheduler.AcquireAsync(origin, CancellationToken.None);
        var second = scheduler.AcquireAsync(origin, CancellationToken.None);
        await AssertPendingAsync(second, "同 origin 第二个获取必须排队（每 origin 1）。");

        await first.DisposeAsync();

        var granted = await second.WaitAsync(Promptly);
        await granted.DisposeAsync();
    }

    [TestMethod]
    public async Task Acquire_GlobalConcurrencyIsCappedAtFour()
    {
        using var scheduler = new FaviconFetchScheduler();

        await AssertGlobalCapacityIntactAsync(scheduler, "cap");
    }

    [TestMethod]
    public async Task Acquire_WaitingForOriginDoesNotOccupyGlobalSlot()
    {
        using var scheduler = new FaviconFetchScheduler();
        var held = await scheduler.AcquireAsync(Origin("blocked.example"), CancellationToken.None);
        var originWaiter = scheduler.AcquireAsync(Origin("blocked.example"), CancellationToken.None);
        await AssertPendingAsync(originWaiter, "同 origin 第二个获取必须排队。");

        // 等 origin 的任务不占全局槽：held 占 1 个全局槽后，其余 3 个不同 origin 仍可立即全部取得。
        var others = new List<IAsyncDisposable>();
        for (var index = 0; index < FaviconFetchScheduler.GlobalConcurrency - 1; index++)
        {
            others.Add(
                await scheduler.AcquireAsync(Origin($"free{index}.example"), CancellationToken.None).WaitAsync(Promptly));
        }

        // 此刻全局 4 槽确已占满（held＋3）：origin 空闲的第五个获取必须停在全局等待上。
        var globalWaiter = scheduler.AcquireAsync(Origin("free-overflow.example"), CancellationToken.None);
        await AssertPendingAsync(globalWaiter, "全局 4 槽占满时第五个获取必须排队。");

        foreach (var other in others)
        {
            await other.DisposeAsync();
        }

        await held.DisposeAsync();
        foreach (var pending in new[] { originWaiter, globalWaiter })
        {
            var granted = await pending.WaitAsync(Promptly);
            await granted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Acquire_WaiterCancelledOnGlobal_ReturnsItsOriginSlot()
    {
        using var scheduler = new FaviconFetchScheduler();
        var holders = new List<IAsyncDisposable>();
        for (var index = 0; index < FaviconFetchScheduler.GlobalConcurrency; index++)
        {
            holders.Add(await scheduler.AcquireAsync(Origin($"held{index}.example"), CancellationToken.None));
        }

        using var queued = new CancellationTokenSource();
        var waiter = scheduler.AcquireAsync(Origin("cancelled.example"), queued.Token);
        await AssertPendingAsync(waiter, "全局占满时取得 origin 后必须停在全局等待。");

        await queued.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(Promptly));
        foreach (var holder in holders)
        {
            await holder.DisposeAsync();
        }

        // 被取消的等待者必须把它已取得的 origin 槽还回来。
        var next = await scheduler.AcquireAsync(Origin("cancelled.example"), CancellationToken.None).WaitAsync(Promptly);
        await next.DisposeAsync();
    }

    // ---- 断言助手 ----

    /// <summary>全局容量恰为 4 的行为学证明：4 个不同 origin 立即取得、第 5 个排队；释放后
    /// 第 5 个立即补位（既不泄漏——取不满 4，也不膨胀——第 5 个提前放行）。</summary>
    internal static async Task AssertGlobalCapacityIntactAsync(FaviconFetchScheduler scheduler, string prefix)
    {
        var acquisitions = Enumerable.Range(0, FaviconFetchScheduler.GlobalConcurrency)
            .Select(index => scheduler.AcquireAsync(Origin($"{prefix}{index}.example"), CancellationToken.None))
            .ToArray();
        var overflow = scheduler.AcquireAsync(Origin($"{prefix}-overflow.example"), CancellationToken.None);

        var held = new List<IAsyncDisposable>();
        try
        {
            held.AddRange(await Task.WhenAll(acquisitions).WaitAsync(Promptly));
            await AssertPendingAsync(overflow, "全局并发上限必须恰为 4：第 5 个获取不得放行（幻影槽位）。");
        }
        finally
        {
            foreach (var permit in held)
            {
                await permit.DisposeAsync();
            }
        }

        var granted = await overflow.WaitAsync(Promptly);
        await granted.DisposeAsync();
    }

    /// <summary>每 origin 容量恰为 1 的行为学证明：首个立即取得、同 origin 第二个排队；释放后立即补位。</summary>
    internal static async Task AssertOriginCapacityIntactAsync(FaviconFetchScheduler scheduler, Uri origin)
    {
        var first = await scheduler.AcquireAsync(origin, CancellationToken.None).WaitAsync(Promptly);
        var second = scheduler.AcquireAsync(origin, CancellationToken.None);
        await AssertPendingAsync(second, "每 origin 上限必须恰为 1：同 origin 第二个获取不得放行。");

        await first.DisposeAsync();

        var granted = await second.WaitAsync(Promptly);
        await granted.DisposeAsync();
    }

    private static async Task AssertPendingAsync(Task task, string because)
    {
        if (await Task.WhenAny(task, Task.Delay(PendingObservation)) != task)
        {
            return;
        }

        // 提前完成：先观察结果（异常原样上浮），再以并发上限违例报失败。
        await task;
        Assert.Fail(because);
    }
}
