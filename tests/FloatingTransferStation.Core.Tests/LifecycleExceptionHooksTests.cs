using System.Runtime.CompilerServices;
using FloatingTransferStation.Services;
using FloatingTransferStation.Tests;

namespace FloatingTransferStation.Core.Tests;

/// <summary>
/// 进程级未处理异常观测挂钩（批次 2026-11-16 剪贴板锁死事故 E3）：即发即弃任务的故障在
/// 终结时浮现，此前完全不可见——挂钩把它接进生命周期日志，且不改默认崩溃策略（进程不因
/// 未观察任务异常终止、不调用 SetObserved）。
/// </summary>
[TestClass]
public sealed class LifecycleExceptionHooksTests
{
    [TestMethod]
    public async Task Attach_UnobservedTaskFaultIsRecordedAndProcessKeepsRunning()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        using var hooks = LifecycleExceptionHooks.Attach(new LifecycleLog(logPath));

        // 真实路径：抛弃一个会故障的任务、不观察它的异常，逼终结器浮现。
        AbandonFaultedTask();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!File.Exists(logPath) && DateTime.UtcNow < deadline)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }

        Assert.IsTrue(File.Exists(logPath), "未观察任务异常必须经挂钩落进生命周期日志。");
        var text = File.ReadAllText(logPath);
        StringAssert.Contains(text, "|异常|失败|未观察任务异常 System.InvalidOperationException: 注入的未观察任务异常。");
        // 走到这里即进程未因该异常终止：默认崩溃策略零变化。
    }

    [TestMethod]
    public void Dispose_DetachesBothHooks()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var log = new LifecycleLog(logPath);

        using (LifecycleExceptionHooks.Attach(log))
        {
        }

        log.UnhandledException(new UnhandledExceptionEventArgs(new InvalidOperationException("直接写点照常"), true));
        AbandonFaultedTask();
        for (var attempt = 0; attempt < 20; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        var lines = File.ReadAllLines(logPath);
        Assert.AreEqual(1, lines.Length, "摘除挂钩后，终结浮现的未观察任务异常不得再由挂钩入日志。");
        StringAssert.Contains(lines[0], "直接写点照常");
    }

    /// <summary>不内联：返回后该任务及其异常立即不可达（调试器/JIT 不延长其存活）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AbandonFaultedTask()
    {
        _ = Task.Run(() => throw new InvalidOperationException("注入的未观察任务异常。"));
    }
}
