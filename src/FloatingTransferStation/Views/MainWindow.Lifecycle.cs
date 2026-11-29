using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FloatingTransferStation.Models;
using FloatingTransferStation.Services;
using FloatingTransferStation.ViewModels;

namespace FloatingTransferStation.Views;

public partial class MainWindow : Window
{

    // 尺寸拖拽的目标矩形统一经 ApplyPlacement（与启动/展开同一原子通道，契约 #6/#12）：
    // 贴边左缘由目标宽度推导（WindowController.Expanded 的 Left＝工作区右缘−可见宽），
    // 不读上次布局的 ActualWidth——快拖时陈旧宽度会把末帧宽度变化量固化为右缘空隙
    // 或越屏（同帧多 delta 下尤其明显，2026-11-06 修复）。
    private void WidthThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var work = CurrentWorkArea();
        _settings = (_settings with { PanelWidth = _settings.PanelWidth - e.HorizontalChange })
            .Normalize(work.Width, work.Height);
        ApplyPlacement(WindowController.Expanded(work, _settings));
    }

    private void HeightThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var work = CurrentWorkArea();
        _settings = (_settings with { WindowHeight = _settings.WindowHeight + e.VerticalChange })
            .Normalize(work.Width, work.Height);
        ApplyPlacement(WindowController.Expanded(work, _settings));
    }

    private void HeaderThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var work = CurrentWorkArea();
        _settings = (_settings with { Top = _settings.Top + e.VerticalChange })
            .Normalize(work.Width, work.Height);
        Top = work.Top + _settings.Top;
    }

    private async void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        try
        {
            await SaveSettingsAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus("窗口尺寸暂未保存。");
        }
    }

    private void ReapplyCurrentPlacement()
    {
        var work = CurrentWorkArea();
        if (_viewModel.IsExternalDropRailVisible)
        {
            ApplyPlacement(WindowController.CategoryRail(work, _settings));
        }
        else if (_viewModel.IsPanelExpanded)
        {
            ApplyPlacement(WindowController.Expanded(work, _settings));
        }
        else
        {
            ApplyPlacement(WindowController.Collapsed(
                work,
                _settings,
                _viewModel.DefaultCapturePanel.Category));
        }
    }

    private static WorkArea CurrentWorkArea()
    {
        var area = SystemParameters.WorkArea;
        return new WorkArea(area.Left, area.Top, area.Width, area.Height);
    }

    /// <summary>
    /// 重申置顶：Topmost 只在 HWND 创建时写入一次，之后出现的其他置顶窗口
    /// （截图贴图、同类悬浮工具等）会排到面板上方。周期性把窗口抬回置顶带
    /// 最高层，不移动、不改大小、不抢焦点；自有设置窗作为 owned 窗口仍在其上。
    /// IME 输入敏感期（编辑器持焦或组合中，见 IsImeInputSensitive）整体抑制——
    /// 不发起任何 z 序变更调用，防候选窗被压到面板下面；编辑结束后下一轮
    /// 周期重申（≤2 秒）恢复层级。
    /// </summary>
    private void ReassertTopmost()
    {
        if (_isClosing ||
            _windowSource?.Handle is not { } handle || handle == 0 ||
            !IsVisible)
        {
            return;
        }

        if (IsImeInputSensitive)
        {
            return;
        }

        NativeMethods.SetWindowPos(
            handle,
            NativeMethods.HwndTopmost,
            0,
            0,
            0,
            0,
            NativeMethods.SwpNoSize | NativeMethods.SwpNoMove | NativeMethods.SwpNoActivate);
    }

    private void ApplyPlacement(WindowPlacement placement)
    {
        // 矩形权威仲裁（#12 例外条款①）：放置动画期间矩形权威归 animator——先取消
        // （到达动画终态，经终态的权威交接）再应用新放置；取消不回调完成，WPF 账本
        // 由本次应用收口。
        _edgePeekAnimator?.Cancel(applyTerminal: true);
        CancelPanelCollapseExit();
        CancelCollapsedVisualHandoff();
        if (TryApplyPlacementAtomically(placement))
        {
            return;
        }

        ApplyPlacementThroughWindowProperties(placement);
    }

    /// <summary>
    /// 迁移原子性：一次面板状态迁移只允许一次窗口矩形变更。对已创建 HWND 的窗口，
    /// 先用一次 Win32 SetWindowPos 直接应用终态矩形（物理像素），再在守卫下对齐 WPF
    /// 尺寸/位置账本；守卫把对齐期间任何 WM_WINDOWPOSCHANGING 的中间矩形改写回终态
    /// （矩形相等时为 no-op），避免陈旧 DP 混合值重推出可见的中间矩形。
    /// </summary>
    private bool TryApplyPlacementAtomically(WindowPlacement placement)
    {
        var source = _windowSource;
        var handle = source?.Handle ?? 0;
        if (source is null || handle == 0 || source.CompositionTarget is null)
        {
            return false;
        }

        // DIP 数值为权威，仅在调用边界换算一次；两条锚定边各自取整后相减得到跨度，
        // 保证右缘与底缘换算后不因取整漂移。
        var transform = source.CompositionTarget.TransformToDevice;
        var left = (int)Math.Round(placement.Left * transform.M11);
        var top = (int)Math.Round(placement.Top * transform.M22);
        var width = (int)Math.Round((placement.Left + placement.Width) * transform.M11) - left;
        var height = (int)Math.Round((placement.Top + placement.Height) * transform.M22) - top;
        _placementTargetRectangle = (left, top, width, height);
        try
        {
            NativeMethods.SetWindowPos(
                handle,
                0,
                left,
                top,
                width,
                height,
                NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
            Width = placement.Width;
            Height = placement.Height;
            Left = placement.Left;
            Top = placement.Top;
        }
        finally
        {
            _placementTargetRectangle = null;
        }

        return true;
    }

    /// <summary>构造期（HWND 未创建）的纯属性路径：Show 之前无闪现风险，保持原顺序。</summary>
    private void ApplyPlacementThroughWindowProperties(WindowPlacement placement)
    {
        var expandsHorizontally = placement.Width > ActualWidth;
        var expandsVertically = placement.Height > ActualHeight;
        if (expandsHorizontally)
        {
            Width = placement.Width;
        }

        if (expandsVertically)
        {
            Height = placement.Height;
        }

        Left = placement.Left;
        Top = placement.Top;
        if (!expandsHorizontally)
        {
            Width = placement.Width;
        }

        if (!expandsVertically)
        {
            Height = placement.Height;
        }
    }

    private async Task SaveSettingsAsync()
    {
        await _settingsSaveGate.WaitAsync();
        try
        {
            await _store.SaveSettingsAsync(_settings);
        }
        finally
        {
            _settingsSaveGate.Release();
        }
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _topmostTimer.Stop();
        _edgePeekExpandIntentTimer.Stop();
        _autoCleanupCheckTimer.Stop();
        _updateCheckTimer.Stop();
        // 关闭时取消挂起的左半单击送达（窗口销毁后送达目标与状态条均无意义）。
        CancelPendingTextDelivery();
        DisposeQuickLaunch();
        DisposeLauncherDiscovery();
        if (_allowClose)
        {
            StopClipboardListening();
            return;
        }

        e.Cancel = true;
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        IsEnabled = false;
        // 仍在编辑的卡片先提交:在操作门封门前注册,编辑内容随最终保存落盘;
        // 否则窗口销毁期的失焦回调会在封门后再注册操作并抛出异常。
        CommitCardTextEditing();
        _ = TrySetGlobalHotkey(false);
        // 生命周期日志：优雅关闭的起点（谁发起）与终点（冲刷保存落定）——每条退出路径都留痕。
        var shutdownWatch = Stopwatch.StartNew();
        _lifecycleLog?.ShutdownStarted(_pendingExitReason ?? DefaultExitReason);
        var operationCancellation = _windowOperationCancellation;
        try
        {
            operationCancellation.Cancel();
            _reviewSaveTimer.Stop();
            TrackPendingOperation(FlushReviewAsync());
            await DrainPendingOperationsAsync();
            _dailyReviews?.StopWatching();
            await _mutations.SaveForShutdownAsync(() => _store.SaveSettingsAsync(_settings));
            // 关闭序列保存成功后,可撤销删除不再恢复,清理其保留的图片文件。
            _mutations.DiscardUndoableBatches();
            operationCancellation.Dispose();
            _allowClose = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(Close));
            _lifecycleLog?.ShutdownCompleted(shutdownWatch.Elapsed);
        }
        catch (Exception exception)
        {
            operationCancellation.Dispose();
            _windowOperationCancellation = new CancellationTokenSource();
            _isClosing = false;
            IsEnabled = true;
            _topmostTimer.Start();
            ShowStatus("退出前保存失败，悬浮中转站暂未关闭。");
            _lifecycleLog?.ShutdownFailed(exception);
        }
    }

    /// <summary>未显式登记原因时的关闭原因：窗口关闭请求本身（Alt+F4、任务管理器「结束
    /// 任务」、外部 WM_CLOSE 等同路到达）。</summary>
    private const string DefaultExitReason = "窗口关闭请求（Alt+F4／任务管理器结束任务／外部关闭请求）";

    /// <summary>关闭排空等待上界（2026-11-16 R4）：在途操作（含送达）总体有界，超时
    /// 记录后继续关——「关不掉→被安装器强杀」的链条（H4）就此闭合。10s 覆盖最慢
    /// 组合（送达备份读 2s＋写重试＋前台谓词 2s＋图片归一化等）仍有余量。实例字段
    /// 供测试注入短时限（生产行为＝默认值）。</summary>
    internal TimeSpan PendingDrainTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private async Task DrainPendingOperationsAsync()
    {
        Task[] operations;
        lock (_pendingOperationsLock)
        {
            operations = [.. _pendingOperations];
        }

        if (operations.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(operations).WaitAsync(PendingDrainTimeout);
        }
        catch (TimeoutException)
        {
            // 超时即弃等继续关：残留任务由各自的移除续体观察收尾，不无限等待。
            _clipboardAccess.LogDrainTimeout(
                $"关闭排空等待 {PendingDrainTimeout.TotalSeconds:0}s 超时（{operations.Length} 项在途未收尾），继续关闭。");
        }
    }

    private void StopClipboardListening()
    {
        if (_windowSource is null)
        {
            return;
        }

        NativeMethods.RemoveClipboardFormatListener(_windowSource.Handle);
        _windowSource.RemoveHook(WndProc);
        _windowSource = null;
    }
}
