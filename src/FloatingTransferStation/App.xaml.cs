using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using FloatingTransferStation.Models;
using FloatingTransferStation.Services;
using FloatingTransferStation.Views;

namespace FloatingTransferStation;

public partial class App : Application
{
    // --relocated：搬迁后自动重启的实例。旧实例先写登记再退本进程，互斥锁短暂
    // 仍被旧实例持有，因此仅此模式允许限时重试等待锁释放；普通双启动保持立即失败。
    private static readonly TimeSpan RelocatedMutexRetryTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RelocatedMutexRetryInterval = TimeSpan.FromMilliseconds(200);

    private AppLifecycleService? _lifecycle;
    private ClipboardAccessService? _clipboardAccess;

    // 进程生命周期日志（批次 2026-11-16 E3）：<数据根>\logs\lifecycle.log——启动、各类
    // 提前退出、优雅关闭、致命异常与进程退出都经它留下「谁、何时、为什么」。装配失败
    // 即无日志运行，绝不影响启动本身。
    private LifecycleLog? _lifecycleLog;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var startupWatch = Stopwatch.StartNew();
        // FTS_PREVIEW_DATA_DIR / FTS_PREVIEW_THEME 仅供本机预览与截图取证：
        // 用隔离数据目录启动，并可强制亮/暗主题，绝不触碰已安装应用的数据。
        var previewDataDirectory = Environment.GetEnvironmentVariable("FTS_PREVIEW_DATA_DIR");
        var isPreviewInstance = !string.IsNullOrWhiteSpace(previewDataDirectory);
        _lifecycleLog = CreateLifecycleLog(previewDataDirectory);
        if (_lifecycleLog is { } lifecycleLog)
        {
            // 挂钩进程存活期常驻（不摘除）：退出收尾阶段的未处理异常同样要留痕。
            _ = LifecycleExceptionHooks.Attach(lifecycleLog);
            SessionEnding += (_, sessionArgs) => lifecycleLog.SessionEnding(sessionArgs.ReasonSessionEnding.ToString());
            lifecycleLog.ProcessStarted(isPreviewInstance, e.Args);
        }

        DispatcherUnhandledException += (_, args) =>
        {
            _lifecycleLog?.DispatcherUnhandledException(args.Exception);
            MessageBox.Show(
                $"发生未处理的错误：{args.Exception.Message}",
                ProductIdentity.DisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };
        try
        {
            var previewTheme = Environment.GetEnvironmentVariable("FTS_PREVIEW_THEME");
            var isRelaunchedAfterRelocation = e.Args.Contains(DataDirectoryChangeService.RelaunchArgument);

            _lifecycle = new AppLifecycleService();
            var lifecycleStarted = string.IsNullOrWhiteSpace(previewDataDirectory)
                ? TryStartWithRelocationRetry(isRelaunchedAfterRelocation)
                : _lifecycle.TryStart(PreviewMutexName(previewDataDirectory));
            if (!lifecycleStarted)
            {
                if (isRelaunchedAfterRelocation)
                {
                    MessageBox.Show(
                        "迁移后自动启动等待超时，请手动启动悬浮中转站。",
                        ProductIdentity.DisplayName,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                _lifecycleLog?.StartupAborted(
                    isRelaunchedAfterRelocation
                        ? "迁移后自动启动等待单实例锁释放超时"
                        : "单实例锁被占用（另一实例在运行）");
                Shutdown();
                return;
            }

            // 启动数据根归一（预览实例绝不触碰已安装数据）：旧形状登记经既有原子
            // 管线迁到同父「悬浮中转站」文件夹；失败保旧运行＋状态条告警。
            // 成功路径与设置内手动变更同路（--relocated 拉起新实例，本实例退出）。
            StartupDataDirectoryMigrationResult? startupMigration = null;
            if (!isPreviewInstance)
            {
                startupMigration = await StartupDataDirectoryMigration.TryMigrateAsync(
                    new WindowsDataDirectorySettings());
                if (startupMigration.ExitApplication)
                {
                    if (startupMigration.Warning is not null)
                    {
                        MessageBox.Show(
                            startupMigration.Warning,
                            ProductIdentity.DisplayName,
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }

                    _lifecycleLog?.StartupAborted(
                        $"数据目录启动迁移已提交，本实例让位给迁移后的新实例（{startupMigration.Warning ?? "无提示"}）");
                    Shutdown();
                    return;
                }
            }

            var paths = string.IsNullOrWhiteSpace(previewDataDirectory)
                ? AppPaths.CreateDefault(new WindowsDataDirectorySettings())
                : AppPaths.ForTests(previewDataDirectory);
            if (string.Equals(previewTheme, "dark", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(previewTheme, "light", StringComparison.OrdinalIgnoreCase))
            {
                DesignThemeManager.PreviewOverride = previewTheme == "dark"
                    ? DesignTheme.Dark
                    : DesignTheme.Light;
            }

            // 装配方向（无循环依赖）：注册表数据目录 → preferences.json。插件目录
            // 结构性内嵌为数据根 plugins，无独立偏好，随数据目录一起移动。
            var store = new LocalStore(paths, new AtomicTextWriter());
            var preferences = await store.LoadPreferencesAsync();
            // 一次性偏好迁移（契约 59）：实验开关默认开启的存量收敛。先于主窗构造
            // ＝功能面单一下发路径；「启动只读不写」的既有例外＝一次性版本戳迁移
            // （QuickLaunchMigration 先例）。
            preferences = await new ExperimentalDefaultsMigration(store).EnsureAsync(preferences);

            var board = new BoardService();
            var normalizer = new ImageNormalizer(paths.ImagesDirectory);
            var settings = await store.LoadSettingsAsync();
            var pluginCatalog = new PluginCatalog(
                paths,
                Path.Combine(AppContext.BaseDirectory, "plugins"),
                new AtomicTextWriter());
            await pluginCatalog.LoadAsync();
            MainWindow? window = null;
            void ShowStatus(string message) => window?.ShowStatus(message);
            var boardOperationGate = new BoardOperationGate();
            var defaultCaptureCategory = new DefaultCaptureCategoryState();
            // 收集落点子分组（契约 #57 修订，会话态）：镜像 defaultCaptureCategory 装配
            // ——同一单例注入捕获/外部导入/VM 三处（环差分与落点求值共享一份状态）。
            var defaultSubgroup = new DefaultSubgroupState();
            var captureDeduplicationGate = new CaptureDeduplicationGate();
            var windowsDataImageReader = new WindowsDataImageReader();
            // 剪贴板访问单入口（2026-11-16 根治重构）：全进程一份——采集读、复制/送达
            // 写、备份读、设置窗写共享同一 STA 线程与 clipboard.log；诊断面沿
            // update.log 的 logs 惯例落数据根。
            var clipboardAccess = new ClipboardAccessService(
                new ClipboardPayloadReader(windowsDataImageReader),
                new DiagnosticsLog(Path.Combine(paths.DataDirectory, "logs", "clipboard.log")));
            _clipboardAccess = clipboardAccess;
            var externalDropPayloadReader = new ExternalDropPayloadReader(
                windowsDataImageReader);
            var mutations = new BoardMutationService(board, store, ShowStatus, boardOperationGate);
            // DeepSeek 接入地基（1.27.0）：显式装配，别处不做隐藏加密调用或请求构造。
            // AI 整理编排（1.41.0）复用同一客户端实例（契约 #28 唯一模型口径）。
            var secretProtector = new DpapiSecretProtector();
            var deepSeekClient = new DeepSeekClient();
            var aiTextOrganizer = new AiTextOrganizer(deepSeekClient);
            // AI 识图命名调度（c2 管线接线）：唯一编排点，两条采集管线与主窗共享同一
            // 实例（门控镜像由主窗 ApplyPreferences/构造段下发）。闭包沿上方 ShowStatus
            // 先例——window 构造完成后自然生效；操作令牌按次读当前值（搬迁恢复会整体
            // 替换令牌源）。
            var aiImageNaming = new AiImageNamingScheduler(
                new AiImageNamingOrganizer(deepSeekClient),
                board,
                mutations,
                secretProtector,
                () => window?.CurrentPreferences ?? preferences,
                ShowStatus,
                task => window?.TrackPendingOperation(task),
                () => window?.WindowOperationToken ?? CancellationToken.None,
                Dispatcher);
            var clipboardCapture = new ClipboardCaptureService(
                clipboardAccess,
                normalizer,
                board,
                store,
                ShowStatus,
                operationGate: boardOperationGate,
                defaultCaptureCategory: defaultCaptureCategory,
                pluginCatalog: pluginCatalog,
                deduplicationGate: captureDeduplicationGate,
                defaultSubgroup: defaultSubgroup,
                aiImageNaming: aiImageNaming);
            var externalDropImport = new ExternalDropImportService(
                normalizer,
                board,
                store,
                ShowStatus,
                boardOperationGate,
                pluginCatalog,
                defaultSubgroup,
                aiImageNaming);
            // 检查更新与一键更新（契约 #26）：更新服务组合根装配单例，UI 只做接线。
            var updateService = new UpdateService();
            window = new MainWindow(
                board,
                store,
                settings,
                clipboardCapture,
                mutations,
                new DragPayloadService(),
                externalDropPayloadReader,
                externalDropImport,
                defaultCaptureCategory,
                preferences: preferences,
                preferencesStore: store,
                startupManager: new WindowsStartupManager(),
                dataDirectory: paths.DataDirectory,
                pluginCatalog: pluginCatalog,
                operationGate: boardOperationGate,
                dataDirectoryChangeService: isPreviewInstance
                    ? null
                    : DataDirectoryChangeService.CreateDefault(new WindowsDataDirectorySettings()),
                secretProtector: secretProtector,
                deepSeekClient: deepSeekClient,
                aiTextOrganizer: aiTextOrganizer,
                updateService: updateService,
                launcherStore: store,
                launcherDiscoveryStore: store,
                appLauncher: new FloatingTransferStation.Services.AppLauncher(
                    packagedActivator: new FloatingTransferStation.Launcher.ShellPackagedAppActivator().Activate),
                defaultSubgroup: defaultSubgroup,
                aiImageNamingScheduler: aiImageNaming,
                clipboardAccess: clipboardAccess,
                lifecycleLog: _lifecycleLog);
            MainWindow = window;
            // 先显示收起态窗口：分类轨只依赖已装载的偏好与设置，板面数据转入
            // 后台装载，大数据量不再拖住启动到可见的时间（见 LoadBoardInBackgroundAsync）。
            window.Show();
            if (startupMigration?.Warning is { } migrationWarning)
            {
                window.ShowStatus(migrationWarning);
            }

            _ = LoadBoardInBackgroundAsync(
                store,
                board,
                normalizer,
                settings,
                preferences,
                window,
                boardOperationGate);

            // 搬迁后的延迟清理：此刻已在新目录拿到单实例锁，按形状守卫删除旧受管目录。
            // 删除可能涉及大量文件，放后台执行，结果经状态条提示。
            _ = Task.Run(() => DataDirectoryCleanupProcessor.Run(paths.DataDirectory))
                .ContinueWith(
                    cleanup =>
                    {
                        if (cleanup.Result is { } notice)
                        {
                            window.ShowStatus(notice);
                        }
                    },
                    TaskScheduler.FromCurrentSynchronizationContext());
            _lifecycleLog?.StartupCompleted(startupWatch.Elapsed);
        }
        catch (Exception exception)
        {
            _lifecycleLog?.StartupFailed(exception);
            MessageBox.Show(
                $"悬浮中转站启动失败：{exception.Message}",
                ProductIdentity.DisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// 板面数据后台装载：装载（含逐图存在性校验与记录迁移）在操作门内进行，
    /// 装载期间到达的剪贴板捕获在门上排队、装载完成后按序补录，不丢失、不乱序。
    /// 全量图片修复扫描进一步延后到空闲。装载只回填内存集合，失败时状态条提示，
    /// 磁盘上的 board.json 及其 .bak 不受影响。
    /// </summary>
    private static async Task LoadBoardInBackgroundAsync(
        LocalStore store,
        BoardService board,
        ImageNormalizer normalizer,
        WindowSettings settings,
        AppPreferences preferences,
        MainWindow window,
        BoardOperationGate operationGate)
    {
        try
        {
            var migrated = await operationGate.RunAsync(async () =>
            {
                var snapshot = await store.LoadBoardAsync();
                board.Restore(snapshot);
                var afterReview = await new DailyReviewMigration(store).EnsureAsync(board, settings);
                var afterNames = await new CategoryNameMigration(store).EnsureAsync(afterReview);
                // 快捷启动迁移（#30）链末段：板面收编 → 名称归位 → 版本戳
                // （首选项戳落 preferences.json，经窗口回采防止后续偏好保存回退戳值）。
                return await new QuickLaunchMigration(store, store).EnsureAsync(board, afterNames, preferences);
            });
            if (!ReferenceEquals(migrated.Settings, settings))
            {
                await window.Dispatcher.InvokeAsync(() => window.AdoptMigratedSettings(migrated.Settings));
            }

            if (!ReferenceEquals(migrated.Preferences, preferences))
            {
                await window.Dispatcher.InvokeAsync(() => window.AdoptMigratedPreferences(migrated.Preferences));
            }

            // 板面装载成功：置闸门并补跑一次自动清理巡检（建基线或到期清扫）。
            // 装载失败路径不调用 → 本会话绝不清扫（看不见内容时不删除）。
            await window.Dispatcher.InvokeAsync(window.OnBoardLoadCompleted);

            var imagePaths = BoardCategoryCatalog.Ordered
                .SelectMany(category => board.Items(category))
                .Where(item => item.Kind == BoardItemKind.Image)
                .Select(item => item.ImageAbsolutePath!)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();
            await window.Dispatcher.InvokeAsync(
                () => _ = normalizer.RepairStoredImagesOnceAsync(imagePaths),
                DispatcherPriority.ApplicationIdle);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await window.Dispatcher.InvokeAsync(
                () => window.ShowStatus("历史内容装载失败，部分内容暂时不可见，重启应用可重试。"));
        }
    }

    private bool TryStartWithRelocationRetry(bool isRelaunchedAfterRelocation)
    {
        if (!isRelaunchedAfterRelocation)
        {
            return _lifecycle!.TryStart();
        }

        var deadline = DateTime.UtcNow + RelocatedMutexRetryTimeout;
        while (true)
        {
            if (_lifecycle!.TryStart())
            {
                return true;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            Thread.Sleep(RelocatedMutexRetryInterval);
        }
    }

    /// <summary>
    /// 生命周期日志的落点解析，先于一切启动逻辑就绪：预览实例用预览数据目录，常规实例读
    /// 登记的数据目录（与主流程同一解析）。登记读取或路径解析失败即无日志运行——日志
    /// 绝不反过来影响启动（真实的数据目录故障由主流程照常报「启动失败」）。
    /// </summary>
    private static LifecycleLog? CreateLifecycleLog(string? previewDataDirectory)
    {
        try
        {
            var dataDirectory = string.IsNullOrWhiteSpace(previewDataDirectory)
                ? AppPaths.CreateDefault(new WindowsDataDirectorySettings()).DataDirectory
                : AppPaths.ForTests(previewDataDirectory).DataDirectory;
            return new LifecycleLog(LifecycleLog.PathFor(dataDirectory));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or
                System.Security.SecurityException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 退出记录先于一切收尾：其后任一步出问题，「进程退出」之前的最后一条记录就是线索。
        _lifecycleLog?.ProcessExited(e.ApplicationExitCode);
        _clipboardAccess?.Dispose();
        _lifecycle?.Dispose();
        base.OnExit(e);
    }

    private static string PreviewMutexName(string previewDataDirectory)
    {
        // 预览实例按数据目录独立加锁，不与已安装应用的单实例互斥争夺。
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(previewDataDirectory)))[..16];
        return $"{FloatingTransferStation.Services.SingleInstanceGuard.ApplicationMutexName}.preview.{hash}";
    }
}
