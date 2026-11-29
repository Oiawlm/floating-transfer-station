namespace FloatingTransferStation.Services;

/// <summary>
/// 进程级未处理异常观测挂钩（批次 2026-11-16 剪贴板锁死事故 E3）：把 .NET 的两个进程级
/// 异常事件接到生命周期日志——<see cref="AppDomain.UnhandledException"/>（任何线程上的未处理
/// 异常，进程随后终止）与 <see cref="TaskScheduler.UnobservedTaskException"/>（即发即弃任务的
/// 故障在终结时才浮现）。只记录，不改默认崩溃策略：不吞 AppDomain 级异常、不调用
/// <c>SetObserved</c>（.NET 起默认不因未观察任务异常崩溃，保持原样）。返回的句柄用于摘除
/// 挂钩（测试用；生产挂上后进程存活期常驻）。
/// </summary>
public static class LifecycleExceptionHooks
{
    public static IDisposable Attach(LifecycleLog log)
    {
        UnhandledExceptionEventHandler unhandled = (_, args) => log.UnhandledException(args);
        EventHandler<UnobservedTaskExceptionEventArgs> unobserved = (_, args) =>
            log.UnobservedTaskException(args.Exception);
        AppDomain.CurrentDomain.UnhandledException += unhandled;
        TaskScheduler.UnobservedTaskException += unobserved;
        return new Detachment(unhandled, unobserved);
    }

    private sealed class Detachment : IDisposable
    {
        private readonly UnhandledExceptionEventHandler _unhandled;
        private readonly EventHandler<UnobservedTaskExceptionEventArgs> _unobserved;

        public Detachment(
            UnhandledExceptionEventHandler unhandled,
            EventHandler<UnobservedTaskExceptionEventArgs> unobserved)
        {
            _unhandled = unhandled;
            _unobserved = unobserved;
        }

        public void Dispose()
        {
            AppDomain.CurrentDomain.UnhandledException -= _unhandled;
            TaskScheduler.UnobservedTaskException -= _unobserved;
        }
    }
}
