using System.Collections.Concurrent;

namespace FloatingTransferStation.Services;

/// <summary>
/// favicon 抓取执行资格调度器（#30 修订，Issue #206）：每 origin 1 × 全局并发 4。
/// 许可获取顺序＝先 origin 后全局（等待 origin 的任务不得占用全局执行槽）；释放顺序
/// 相反。同一时刻每条目至多持有一个 origin 许可——重定向跨 origin 时客户端先释放
/// 当前许可再申请新许可，结构上排除「A 持 origin1 等 origin2、B 反向」死锁。
/// 许可只覆盖网络请求（解码/落盘不占）。origin 键=scheme+host+port 小写。
/// <para><b>释放恰好一次是许可自身的性质</b>（2026-11-16 剪贴板锁死事故批次 E3）：首个许可
/// 同时受宿主作用域守卫与客户端 finally 守卫——双重守卫是防泄漏的结构，任何一方先释放
/// 即生效、另一方为空操作；计数永不因多释放而越界（越界即抛 SemaphoreFullException，
/// 并发时则偷放行留下幻影槽位、之后无辜任务的释放反抛且该 origin 许可永不归还）。</para>
/// <para><b>停机（Dispose）＝安全收敛</b>：停止接纳新获取、唤醒全部等待者（一律按取消语义
/// 退出），在途许可照常释放。信号量不销毁——<see cref="SemaphoreSlim"/> 不触碰
/// <c>AvailableWaitHandle</c> 即无任何非托管资源，保持存活到进程退出是安全的；销毁它们
/// 才会让在途许可的释放抛 <see cref="ObjectDisposedException"/>、让已排队的等待者永久悬挂。</para>
/// </summary>
public sealed class FaviconFetchScheduler : IDisposable
{
    public const int GlobalConcurrency = 4;

    /// <summary>停机信号（进程存活期常驻，不 Dispose——晚到的获取仍需读取它）。</summary>
    private readonly CancellationTokenSource _stop = new();

    private readonly SemaphoreSlim _global = new(GlobalConcurrency, GlobalConcurrency);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _origins = [];

    /// <summary>取得执行资格（origin→全局）；等待 origin 许可期间不占全局槽。
    /// 取消令牌＝调用方的排队/预算令牌，与停机信号合并：任一触发都以
    /// <see cref="OperationCanceledException"/> 结束，已取得的 origin 许可随之归还。</summary>
    public async Task<IAsyncDisposable> AcquireAsync(Uri origin, CancellationToken cancellationToken)
    {
        var originKey = $"{origin.Scheme}://{origin.IdnHost}:{origin.Port}";
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var originSemaphore = _origins.GetOrAdd(originKey, _ => new SemaphoreSlim(1, 1));
        await originSemaphore.WaitAsync(waitToken.Token).ConfigureAwait(false);
        try
        {
            await _global.WaitAsync(waitToken.Token).ConfigureAwait(false);
        }
        catch
        {
            // 全局槽没等到（取消或停机）：归还已取得的 origin 许可后原样上抛。
            originSemaphore.Release();
            throw;
        }

        return new Permit(originSemaphore, _global);
    }

    /// <summary>停机：停止接纳新获取并唤醒全部等待者（取消语义）；可重复调用。</summary>
    public void Dispose() => _stop.Cancel();

    /// <summary>
    /// 执行资格。释放是一次性权利：由单调状态机（Held→Released）承载，恰有一方赢得释放，
    /// 其余释放为空操作——「恰好一次」不依赖任何调用方的自律。
    /// </summary>
    private sealed class Permit(SemaphoreSlim origin, SemaphoreSlim global) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return ValueTask.CompletedTask;
            }

            global.Release();
            origin.Release();
            return ValueTask.CompletedTask;
        }
    }
}
