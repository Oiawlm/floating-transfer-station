using System.Text.RegularExpressions;
using FloatingTransferStation.Services;
using FloatingTransferStation.Tests;

namespace FloatingTransferStation.Core.Tests;

/// <summary>
/// 生命周期日志的记录面锁定（批次 2026-11-16 剪贴板锁死事故 E3）：三类记录——启动、优雅
/// 关闭、注入异常——都落 <c>&lt;数据根&gt;\logs\lifecycle.log</c>，一行一记录（四段格式由
/// DiagnosticsLog 基座承载），异常只记类型全名＋消息首行（截断），IO 失败静默吞，
/// 文件有界（256KB 截断保尾）。
/// </summary>
[TestClass]
public sealed class LifecycleLogTests
{
    private const string LineStart = @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\|";

    [TestMethod]
    public void LifecycleLog_StartupRecordsLandInDataRootLogs()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        Assert.AreEqual(Path.Combine(directory.Root, "logs", "lifecycle.log"), logPath);
        var log = new LifecycleLog(logPath);

        log.ProcessStarted(previewInstance: false, ["--relocated"]);
        log.ProcessStarted(previewInstance: true, []);
        log.StartupCompleted(TimeSpan.FromMilliseconds(1234.5));
        log.StartupAborted("单实例锁被占用（另一实例在运行）");

        var lines = File.ReadAllLines(logPath);
        Assert.AreEqual(4, lines.Length, "每条记录必须恰占一行。");
        Assert.IsTrue(
            Regex.IsMatch(lines[0], LineStart + $"启动\\|里程碑\\|进程启动 版本={Regex.Escape(FloatingTransferStation.ProductIdentity.Version)} PID={Environment.ProcessId} 预览实例=否 参数=\\[--relocated\\]$"),
            $"进程启动记录必须含版本、PID、预览标记与参数，实际：{lines[0]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[1], LineStart + @"启动\|里程碑\|进程启动 版本=\S+ PID=\d+ 预览实例=是 参数=\[\]$"),
            $"预览实例记录必须标明预览，实际：{lines[1]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[2], LineStart + @"启动\|里程碑\|启动完成 主窗口已显示 耗时=1235ms$"),
            $"启动完成记录必须含耗时，实际：{lines[2]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[3], LineStart + @"启动\|里程碑\|启动中止 单实例锁被占用（另一实例在运行）$"),
            $"启动中止记录必须带原因，实际：{lines[3]}");
    }

    [TestMethod]
    public void LifecycleLog_GracefulShutdownRecordsStartAndCompletion()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var log = new LifecycleLog(logPath);

        log.ShutdownStarted("用户请求退出（设置页「退出悬浮中转站」）");
        log.ShutdownCompleted(TimeSpan.FromMilliseconds(42));
        log.SessionEnding("Logoff");
        log.ShutdownBypassed();
        log.ProcessExited(0);
        log.ProcessExited(1);

        var lines = File.ReadAllLines(logPath);
        Assert.IsTrue(
            Regex.IsMatch(lines[0], LineStart + @"关闭\|里程碑\|优雅关闭开始 原因=用户请求退出（设置页「退出悬浮中转站」）$"),
            $"优雅关闭起点必须带发起方，实际：{lines[0]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[1], LineStart + @"关闭\|里程碑\|优雅关闭完成 耗时=42ms$"),
            $"优雅关闭终点必须含耗时，实际：{lines[1]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[2], LineStart + @"关闭\|里程碑\|系统会话结束（Logoff），应用随之退出$"),
            $"系统会话结束必须留痕，实际：{lines[2]}");
        Assert.IsTrue(
            Regex.IsMatch(lines[3], LineStart + @"关闭\|失败\|窗口被销毁但未经优雅关闭序列（关闭前冲刷保存未执行）$"),
            $"绕过优雅关闭的销毁必须显式留痕（不能靠缺少记录来推断），实际：{lines[3]}");
        Assert.IsTrue(Regex.IsMatch(lines[4], LineStart + @"退出\|里程碑\|进程退出 code=0$"), lines[4]);
        Assert.IsTrue(Regex.IsMatch(lines[5], LineStart + @"退出\|里程碑\|进程退出 code=1$"), lines[5]);
    }

    [TestMethod]
    public void LifecycleLog_InjectedExceptionsRecordTypeAndFirstMessageLine()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var log = new LifecycleLog(logPath);
        var injected = new InvalidOperationException("注入的异常首行。\r\n第二行不得入日志。");
        var unobserved = new AggregateException(new InvalidOperationException("注入的未观察任务异常。"));

        log.StartupFailed(injected);
        log.ShutdownFailed(injected);
        log.DispatcherUnhandledException(injected);
        log.UnhandledException(new UnhandledExceptionEventArgs(injected, isTerminating: true));
        log.UnhandledException(new UnhandledExceptionEventArgs(injected, isTerminating: false));
        log.UnhandledException(new UnhandledExceptionEventArgs("不是异常对象的载荷", isTerminating: true));
        log.UnobservedTaskException(unobserved);

        var lines = File.ReadAllLines(logPath);
        Assert.AreEqual(7, lines.Length, "注入的每个异常恰占一行（多行消息不得撑开为多行）。");
        AssertLine(lines[0], @"启动\|失败\|启动失败 System\.InvalidOperationException: 注入的异常首行。$");
        AssertLine(lines[1], @"关闭\|失败\|关闭前保存失败，应用保持运行 System\.InvalidOperationException: 注入的异常首行。$");
        AssertLine(lines[2], @"异常\|失败\|界面线程未处理异常（已弹窗提示并继续运行） System\.InvalidOperationException: 注入的异常首行。$");
        AssertLine(lines[3], @"异常\|致命\|未处理异常（进程将终止） System\.InvalidOperationException: 注入的异常首行。$");
        AssertLine(lines[4], @"异常\|失败\|未处理异常 System\.InvalidOperationException: 注入的异常首行。$");
        AssertLine(lines[5], @"异常\|致命\|未处理异常（进程将终止） （异常对象不可用）$");
        AssertLine(lines[6], @"异常\|失败\|未观察任务异常 System\.InvalidOperationException: 注入的未观察任务异常。$");
        Assert.IsFalse(
            File.ReadAllText(logPath).Contains("第二行", StringComparison.Ordinal),
            "异常消息只记首行。");
    }

    [TestMethod]
    public void LifecycleLog_LongExceptionMessageIsTruncated()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var log = new LifecycleLog(logPath);

        log.StartupFailed(new InvalidOperationException(new string('x', 5000)));

        var line = File.ReadAllText(logPath).TrimEnd();
        var message = line[(line.IndexOf("System.InvalidOperationException: ", StringComparison.Ordinal) +
                            "System.InvalidOperationException: ".Length)..];
        Assert.IsTrue(message.Length < 300, $"超长消息必须截断，实际长度 {message.Length}。");
        Assert.IsTrue(message.EndsWith('…'), "截断必须留下省略号标记。");
    }

    [TestMethod]
    public void LifecycleLog_SwallowsIoFailuresAndKeepsWorking()
    {
        // 日志绝不影响被诊断的流：非法路径与「路径是目录」两类 IO 失败都不得外泄，
        // 且失败不毒化同进程内的后续写入。
        var invalidPathLog = new LifecycleLog("Z:\\bad\0path\\lifecycle.log");
        invalidPathLog.ProcessStarted(previewInstance: false, []);
        invalidPathLog.UnhandledException(new UnhandledExceptionEventArgs(new InvalidOperationException("任意"), true));

        using var directory = new TestDirectory();
        var directoryAsLog = Path.Combine(directory.Root, "occupied");
        Directory.CreateDirectory(directoryAsLog);
        new LifecycleLog(directoryAsLog).ShutdownStarted("任意原因");
        Assert.IsFalse(File.Exists(directoryAsLog), "目标位置是目录时不得产生任何文件。");

        var healthyPath = LifecycleLog.PathFor(directory.Root);
        new LifecycleLog(healthyPath).ProcessStarted(previewInstance: false, []);
        Assert.IsTrue(File.Exists(healthyPath), "IO 失败静默吞之后，后续写入必须照常落盘。");
    }

    [TestMethod]
    public void LifecycleLog_FileIsBoundedWithTailPreserved()
    {
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var log = new LifecycleLog(logPath);
        var filler = new string('x', 120);
        for (var index = 0; index < 3000; index++)
        {
            log.StartupAborted($"记录 {index:D6} {filler}");
        }

        Assert.IsTrue(new FileInfo(logPath).Length <= 256 * 1024, "生命周期日志必须有界（诊断价值在最近的记录）。");
        var text = File.ReadAllText(logPath);
        StringAssert.Contains(text, "记录 002999", "截断必须保尾部。");
        Assert.IsFalse(text.Contains("记录 000000", StringComparison.Ordinal), "截断必须丢弃最早的记录。");
    }

    private static void AssertLine(string line, string pattern)
    {
        Assert.IsTrue(Regex.IsMatch(line, LineStart + pattern), $"记录格式不符，实际：{line}");
    }
}
