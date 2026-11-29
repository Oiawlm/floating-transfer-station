namespace FloatingTransferStation.Services;

/// <summary>
/// 进程生命周期日志（批次 2026-11-16 剪贴板锁死事故 E3）：把「进程何时启动、为何退出、
/// 死于什么」落到 <c>&lt;数据根&gt;\logs\lifecycle.log</c>——任何退出路径都留下谁、何时、
/// 为什么，「无声消失」从此不可能无声。行格式、追加式、256KB 截断与静默吞 IO 错由基座
/// <see cref="DiagnosticsLog"/> 承载；本类只定生命周期事件的阶段与 kind 常量和带固定措辞
/// 的写点（日志文本不随调用点漂移）。只记事实与异常的类型/消息首行，不记任何用户内容。
/// </summary>
public sealed class LifecycleLog : DiagnosticsLog
{
    /// <summary>数据根 logs 目录下的文件名。</summary>
    public const string FileName = "lifecycle.log";

    public const string StartupPhase = "启动";
    public const string ShutdownPhase = "关闭";
    public const string ExitPhase = "退出";
    public const string ExceptionPhase = "异常";

    public const string MilestoneKind = "里程碑";
    public const string FailureKind = "失败";
    public const string FatalKind = "致命";

    /// <summary>异常消息首行的截断长度：只留定位所需的事实，不搬运整段消息。</summary>
    private const int MaxMessageHead = 200;

    public LifecycleLog(string logPath) : base(logPath)
    {
    }

    /// <summary>数据根下的标准落点（<c>&lt;数据根&gt;\logs\lifecycle.log</c>）。</summary>
    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "logs", FileName);

    public void ProcessStarted(bool previewInstance, IReadOnlyList<string> arguments) =>
        Write(
            StartupPhase,
            MilestoneKind,
            $"进程启动 版本={ProductIdentity.Version} PID={Environment.ProcessId} " +
            $"预览实例={(previewInstance ? "是" : "否")} 参数=[{Head(string.Join(' ', arguments))}]");

    public void StartupCompleted(TimeSpan elapsed) =>
        Write(StartupPhase, MilestoneKind, $"启动完成 主窗口已显示 耗时={elapsed.TotalMilliseconds:0}ms");

    /// <summary>启动期的预期退出（单实例锁被占用、数据目录迁移交接等）：不是失败。</summary>
    public void StartupAborted(string reason) => Write(StartupPhase, MilestoneKind, $"启动中止 {reason}");

    public void StartupFailed(Exception exception) =>
        Write(StartupPhase, FailureKind, $"启动失败 {Describe(exception)}");

    /// <param name="reason">退出由谁发起（用户/更新流/外部窗口关闭请求/系统会话结束）。</param>
    public void ShutdownStarted(string reason) =>
        Write(ShutdownPhase, MilestoneKind, $"优雅关闭开始 原因={reason}");

    /// <summary>优雅关闭的冲刷与保存全部落定（窗口随即销毁）。</summary>
    public void ShutdownCompleted(TimeSpan elapsed) =>
        Write(ShutdownPhase, MilestoneKind, $"优雅关闭完成 耗时={elapsed.TotalMilliseconds:0}ms");

    /// <summary>关闭序列失败、应用保持运行（用户看到「退出前保存失败」状态条）。</summary>
    public void ShutdownFailed(Exception exception) =>
        Write(ShutdownPhase, FailureKind, $"关闭前保存失败，应用保持运行 {Describe(exception)}");

    /// <summary>窗口在未走完优雅关闭序列的情况下被销毁——关闭前的冲刷保存没有执行。典型来源：
    /// 外部关闭请求落在窗口的隐藏所有者上（WPF 对 ShowInTaskbar=False 的窗口会建隐藏所有者），
    /// 系统随之销毁被拥有的主窗（如 taskkill 不带 /F）；进程仍以退出码 0 结束，不留这条记录
    /// 就只能靠「少了优雅关闭两行」来推断。</summary>
    public void ShutdownBypassed() =>
        Write(ShutdownPhase, FailureKind, "窗口被销毁但未经优雅关闭序列（关闭前冲刷保存未执行）");

    /// <param name="reason">系统会话结束的原因（注销/关机）。</param>
    public void SessionEnding(string reason) =>
        Write(ShutdownPhase, MilestoneKind, $"系统会话结束（{reason}），应用随之退出");

    public void ProcessExited(int exitCode) =>
        Write(ExitPhase, MilestoneKind, $"进程退出 code={exitCode}");

    /// <summary>任何线程上的未处理异常（进程随后终止）——崩溃前的最后一条记录。</summary>
    public void UnhandledException(UnhandledExceptionEventArgs args) =>
        Write(
            ExceptionPhase,
            args.IsTerminating ? FatalKind : FailureKind,
            $"未处理异常{(args.IsTerminating ? "（进程将终止）" : string.Empty)} {Describe(args.ExceptionObject as Exception)}");

    /// <summary>即发即弃任务的故障在终结时浮现：进程不因此终止（.NET 默认策略不变），
    /// 但此前完全不可见——这里补上记录。</summary>
    public void UnobservedTaskException(AggregateException exception) =>
        Write(
            ExceptionPhase,
            FailureKind,
            $"未观察任务异常 {Describe(exception.InnerExceptions.FirstOrDefault() ?? exception)}");

    /// <summary>界面线程的未处理异常：应用既有兜底弹窗并继续运行（行为零变化），此处留痕。</summary>
    public void DispatcherUnhandledException(Exception exception) =>
        Write(
            ExceptionPhase,
            FailureKind,
            $"界面线程未处理异常（已弹窗提示并继续运行） {Describe(exception)}");

    /// <summary>异常的类型全名＋消息首行（截断）。</summary>
    private static string Describe(Exception? exception)
    {
        if (exception is null)
        {
            return "（异常对象不可用）";
        }

        var newline = exception.Message.IndexOfAny(['\r', '\n']);
        var firstLine = newline >= 0 ? exception.Message[..newline] : exception.Message;
        return $"{exception.GetType().FullName}: {Head(firstLine)}";
    }

    private static string Head(string text) => text.Length <= MaxMessageHead ? text : text[..MaxMessageHead] + "…";
}
