using System.Windows;
using System.Windows.Threading;
using FloatingTransferStation.Models;
using FloatingTransferStation.Services;

namespace FloatingTransferStation.Views;

public partial class MainWindow : Window, ISettingsHost
{
    public Window HostWindow => this;

    public DesignTheme CurrentTheme => _activeDesignTheme;

    public AppPreferences CurrentPreferences => _preferences;

    public IStartupManager StartupManager => _startupManager;

    public string DataDirectory => _dataDirectory;

    public PluginCatalog? PluginCatalog => _pluginCatalog;

    public IReadOnlyList<BoardCategory> CurrentDisplayOrder =>
        _viewModel.Categories.Select(panel => panel.Category).ToArray();

    public string CategoryDisplayName(BoardCategory category) => _settings.CategoryName(category);

    public ISecretProtector SecretProtector => _secretProtector;

    /// <summary>
    /// DeepSeek 连接测试：客户端无状态，key 按设置页当前输入传入；探活是官方
    /// 模型列表端点的 GET /models（零 token 消耗，契约 #28），成功文案模型名恒为
    /// DeepSeekClient.DefaultModel；按后台任务惯例追踪，退出冲刷会等待本次请求
    /// （受客户端 30 秒超时约束）。
    /// </summary>
    public Task<DeepSeekConnectionTestResult> TestDeepSeekConnectionAsync(
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        var operation = _deepSeekClient.TestConnectionAsync(apiKey, cancellationToken);
        TrackPendingOperation(operation);
        return operation;
    }

    /// <summary>
    /// 采纳新的标签显示顺序（乐观提交契约）：同步应用内存与显示顺序——调用方拿到
    /// 任务时面板标签轨已是目标序；返回任务完成＝settings.json 原子持久化完成
    /// （契约 #5 设置改动即时生效并自动保存）；持久化失败回滚内存与显示顺序并经
    /// 状态条提示。
    /// </summary>
    public async Task ApplyCategoryOrderAsync(IReadOnlyList<BoardCategory> displayOrder)
    {
        ArgumentNullException.ThrowIfNull(displayOrder);
        var operation = ApplyCategoryOrderCoreAsync(displayOrder);
        TrackPendingOperation(operation);
        await operation;
    }

    private async Task ApplyCategoryOrderCoreAsync(IReadOnlyList<BoardCategory> displayOrder)
    {
        // 乐观上屏：经 WindowSettings.DisplayOrder 校验收敛后同步重排（async 方法
        // 同步执行到首个 await，故先于保存信号量与磁盘写生效），保存挂起期间
        // 显示序已是目标序。
        var committedOrder = _settings.WithCategoryOrder(displayOrder).DisplayOrder;
        _viewModel.ApplyCategoryOrder(committedOrder);
        await _settingsSaveGate.WaitAsync();
        try
        {
            var originalOrder = _settings.CategoryOrder;
            _settings = _settings.WithCategoryOrder(displayOrder);
            try
            {
                await _store.SaveSettingsAsync(_settings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 只回滚顺序字段（读 catch 时当前 _settings）：保存挂起期间宽高拖拽/
                // 复位等不经信号量的设置突变必须保留；整体快照回滚会踩掉它们。
                _settings = _settings with { CategoryOrder = originalOrder };
                // 回滚守卫：仅当显示序仍停留在本次提交序时才回滚，防旧提交的失败
                // 踩掉其后已生效的新提交（顺序列表为全量快照，写入按终态幂等）。
                if (CurrentDisplayOrder.SequenceEqual(committedOrder))
                {
                    _viewModel.ApplyCategoryOrder(_settings.DisplayOrder);
                }

                ShowStatus("标签顺序暂未保存。");
            }
        }
        finally
        {
            _settingsSaveGate.Release();
        }
    }

    /// <summary>当前分类的子分组槽序（契约 #57 修订，镜像 <see cref="CurrentDisplayOrder"/>
    /// 的 VM 读取口径）：设置页「子分组顺序」节的渲染来源——保存挂起期间即乐观
    /// 目标序。</summary>
    public IReadOnlyList<int> CurrentSubgroupOrder(BoardCategory category) =>
        _viewModel.SubgroupOrder(category);

    /// <summary>子分组槽显示名（名清单逐槽解析），设置页顺序列表按它呈现。</summary>
    public string SubgroupDisplayName(BoardCategory category, int slot) =>
        _settings.SubgroupName(category, slot);

    /// <summary>
    /// 采纳某分类新的子分组槽序（乐观提交契约，镜像 <see cref="ApplyCategoryOrderAsync"/>）：
    /// 同步应用内存与显示顺序（首个 await 之前生效——chip 轨与 BoardService 槽序快照
    /// 已是目标序）；返回任务完成＝settings.json 原子持久化完成；持久化失败回滚内存
    /// 与显示顺序并经状态条提示。
    /// </summary>
    public async Task ApplySubgroupOrderAsync(BoardCategory category, IReadOnlyList<int> order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var operation = ApplySubgroupOrderCoreAsync(category, order);
        TrackPendingOperation(operation);
        await operation;
    }

    private async Task ApplySubgroupOrderCoreAsync(BoardCategory category, IReadOnlyList<int> order)
    {
        // 乐观上屏（镜像 ApplyCategoryOrderCoreAsync）：经读取端整单校验收敛后同步
        // 应用——chip 轨重排＋BoardService 名单/槽序快照重喂（组头与下次进入分区
        // 的组间序随新序；已分区内容不自动重整，沿 #57「进入时一次分区」），保存
        // 挂起期间消费面已是目标序。
        var updated = _settings.WithSubgroupOrder(category, order);
        var committedOrder = updated.SubgroupOrder(category);
        _viewModel.ApplySubgroupOrder(category, committedOrder);
        _board.SetSubgroupDisplay(_viewModel.SubgroupDisplay, updated);
        await _settingsSaveGate.WaitAsync();
        try
        {
            var originalOrders = _settings.SubgroupOrders;
            _settings = _settings.WithSubgroupOrder(category, order);
            try
            {
                await _store.SaveSettingsAsync(_settings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 只回写槽序字段（字段级回滚，保存挂起期间其他设置突变保留）。
                _settings = _settings with { SubgroupOrders = originalOrders };
                // 回滚守卫：仅当该分类槽序仍停留在本次提交序时才回滚，防旧提交的
                // 失败踩掉其后已生效的新提交。
                if (CurrentSubgroupOrder(category).SequenceEqual(committedOrder))
                {
                    _viewModel.ApplySubgroupOrder(category, _settings.SubgroupOrder(category));
                }

                ShowStatus("子分组顺序暂未保存。");
            }
        }
        finally
        {
            _settingsSaveGate.Release();
        }
    }

    /// <summary>
    /// 启用/禁用插件：立即重建采集管线并异步原子持久化；
    /// 持久化失败经状态条提示，界面开关状态保持本次选择。
    /// </summary>
    public async Task ApplyPluginEnabledAsync(string pluginId, bool enabled)
    {
        if (_pluginCatalog is null)
        {
            return;
        }

        var operation = ApplyPluginEnabledCoreAsync(pluginId, enabled);
        TrackPendingOperation(operation);
        await operation;
        // 目录态变化同步插件钮可见性（Issue #240）；无论持久化成败，内存态
        // 已按本次选择重建，均需刷新。
        SyncPluginActionsAvailability();
    }

    private async Task ApplyPluginEnabledCoreAsync(string pluginId, bool enabled)
    {
        var catalog = _pluginCatalog;
        if (catalog is null)
        {
            return;
        }

        try
        {
            await catalog.SetEnabledAsync(pluginId, enabled);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus("插件设置暂未保存。");
        }
    }

    /// <summary>
    /// 写入插件动作设置值：重建动作管线即时生效并原子持久化（1.51.0）；
    /// 持久化失败经状态条提示，界面值保持本次输入。
    /// </summary>
    public async Task SetPluginActionSettingAsync(string pluginId, string actionId, string key, string value)
    {
        if (_pluginCatalog is null)
        {
            return;
        }

        var operation = SetPluginActionSettingCoreAsync(pluginId, actionId, key, value);
        TrackPendingOperation(operation);
        await operation;
        // when 门控可能让全部动作失效（EnabledActions 清空），同步插件钮可见性。
        SyncPluginActionsAvailability();
    }

    private async Task SetPluginActionSettingCoreAsync(string pluginId, string actionId, string key, string value)
    {
        var catalog = _pluginCatalog;
        if (catalog is null)
        {
            return;
        }

        try
        {
            await catalog.SetActionSettingValueAsync(pluginId, actionId, key, value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            ShowStatus("插件设置暂未保存。");
        }
    }

    /// <summary>重新扫描插件目录：重跑发现与状态载入并重建全部管线快照（1.51.0）。</summary>
    public async Task RescanPluginsAsync()
    {
        if (_pluginCatalog is null)
        {
            return;
        }

        var operation = _pluginCatalog.RescanAsync();
        TrackPendingOperation(operation);
        await operation;
        SyncPluginActionsAvailability();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenSettings();
    }

    /// <summary>打开设置窗口；已打开时置前。窗口随主窗主题同步，主窗关闭时一并关闭。</summary>
    public void OpenSettings()
    {
        if (_settingsWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var settings = new SettingsWindow(this, _clipboardAccess) { Owner = this };
        settings.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = settings;
        settings.Show();
    }

    /// <summary>立即应用偏好（主题/界面字体/动效/全局快捷键/复制手势/垃圾桶行为/自动检查更新/置顶分隔样式/短卡片备注开关/AI 整理开关/AI 识图命名开关/启动·自动发现/启动器列数策略/记录 Markdown 阅读视图/分类内子分组/子分组轨点击切换/图片拖出为文件）并异步原子持久化；持久化失败经状态条提示。</summary>
    public void ApplyPreferences(AppPreferences preferences)
    {
        // 开关翻转基准在整体换基前捕获：false→true 翻转触发存量未命名图片补扫。
        var aiImageNamingWasEnabled = _preferences.AiImageNamingEnabled;
        _preferences = preferences;
        ApplyThemePreference(preferences.ThemeMode);
        ApplyInterfaceFontPreference(preferences.InterfaceFont);
        ApplyAnimationsPreference(preferences.AnimationsEnabled);
        TrySetGlobalHotkey(preferences.GlobalHotkeyEnabled);
        ApplyUpdateCheckPreference(preferences.AutoUpdateCheckEnabled);
        ApplyPinnedDividerPreference(preferences.PinnedDivider);
        _viewModel.ShortCardNotesEnabled = preferences.ShortCardNotesEnabled;
        _viewModel.AiOrganizeEnabled = preferences.AiOrganizeEnabled;
        _dragPayload.ExternalFilePayloadsEnabled = preferences.DragOutAsFileEnabled;
        // AI 识图命名开关（#5 唯一管线）：门控镜像即时下发到调度器（唯一开关判断点）；
        // false→true 翻转＝补扫一轮存量未命名图片（ApplicationIdle，沿装载补扫先例，
        // 会话级尝试标记防重）。
        _aiImageNamingScheduler.Enabled = preferences.AiImageNamingEnabled;
        if (preferences.AiImageNamingEnabled && !aiImageNamingWasEnabled)
        {
            Dispatcher.InvokeAsync(
                _aiImageNamingScheduler.EnqueueExistingUnnamedImages,
                DispatcherPriority.ApplicationIdle);
        }

        ApplySubgroupDisplayPreference(preferences.SubgroupDisplay);
        ApplySubgroupRailClickSwitchPreference(preferences.SubgroupRailClickSwitchEnabled);
        ApplyReviewMarkdownViewPreference();
        ApplyLauncherDiscoveryPreference(preferences);
        ApplyLauncherColumnStrategy();
        UpdateDeleteButtonLabel();
        TrackPendingOperation(PersistPreferencesAsync(preferences));
    }

    /// <summary>
    /// 子分组呈现模式下发（契约 #57 唯一管线＝ApplyPreferences 的一部分）：模式切换
    /// 即全分类 Reindex 刷新派生标记（StartsSubgroupRegion 仅 GroupedView 置位）；
    /// 任何切换清 chip 过滤（轨塌缩/出现零残留）；→GroupedView＝触发进入分区（普通区
    /// 存在 ≥2 个不同槽且物理散布才动手，否则 no-op——已聚簇时不写盘）。模式切换必经
    /// 本单点，末尾同步重评零指派引导条（2026-11-06，#57 可用性扩展）。
    /// </summary>
    private void ApplySubgroupDisplayPreference(SubgroupDisplayMode mode)
    {
        _viewModel.SubgroupDisplay = mode;
        _board.SetSubgroupDisplay(mode, _settings);
        ClearSubgroupFilter(reapplyFilter: true);
        if (mode == SubgroupDisplayMode.GroupedView)
        {
            TrackPendingOperation(PartitionContentBucketsForGroupedViewAsync());
        }

        UpdateGroupedViewGuidance();
    }

    /// <summary>
    /// 子分组轨点击切换开关下发（契约 #62 唯一管线＝ApplyPreferences 的一部分）：
    /// 镜像到手势路由层唯一消费点（VM 开关属性）；开→关零残留——过滤激活先清
    ///（照 ApplySubgroupDisplayPreference 同法，ClearSubgroupFilter 内置无激活
    /// 早退）＋驻留 ToolTip 归 null（RefreshSubgroupChipHints 关态组稿恒 null）。
    /// </summary>
    private void ApplySubgroupRailClickSwitchPreference(bool enabled)
    {
        _viewModel.SubgroupRailClickSwitchEnabled = enabled;
        if (!enabled)
        {
            ClearSubgroupFilter(reapplyFilter: true);
        }

        RefreshSubgroupChipHints();
    }

    /// <summary>GroupedView 进入分区：对两个内容桶分类逐个尝试稳定分区（已聚簇的分类
    /// no-op 不写盘）；经 BoardMutationService（快照→原子保存→失败还原→撤销栈）。</summary>
    private async Task PartitionContentBucketsForGroupedViewAsync()
    {
        foreach (var category in BoardCategoryCatalog.Ordered.Where(BoardCategoryCatalog.IsContentBucket))
        {
            await _mutations.PartitionSubgroupsAsync(
                category,
                _windowOperationCancellation.Token);
        }
    }

    /// <summary>
    /// 启动器列数策略下发（契约 #30 修订）：策略权威源＝CurrentPreferences（
    /// ApplyPreferences 已先整体换基）。面板已实现（启动器表面激活过）则推给面板
    /// 依赖属性即时重排；未实现（ItemsHost 不存在）由 UpdateLauncherSurfaceState
    /// 的 Loaded 优先级延迟回放兜底——启动期/表面未激活期的赋值不丢。
    /// </summary>
    private void ApplyLauncherColumnStrategy() => ReplayLauncherColumnStrategy();

    /// <summary>
    /// 置顶分区分隔样式换装（契约 #27）：把当前偏好的候选样式装进窗口级槽位资源，
    /// 容器模板里的分隔元素经 DynamicResource 即时跟随（无重启、无逐容器遍历——
    /// 虚拟化下只有可见容器实现，变更面有界）。样式本体在已合并的
    /// MainWindowStyles.xaml 字典中。
    /// </summary>
    private void ApplyPinnedDividerPreference(PinnedDividerStyle style)
    {
        Resources["PinnedDividerActiveStyle"] = (Style)FindResource(style switch
        {
            PinnedDividerStyle.None => "PinnedDividerNoneStyle",
            PinnedDividerStyle.Dashed => "PinnedDividerDashedStyle",
            PinnedDividerStyle.AccentBar => "PinnedDividerAccentBarStyle",
            _ => "PinnedDividerSolidStyle"
        });
    }

    /// <summary>
    /// 设置窗口的全局快捷键开关：开启时先注册系统热键，成功才落偏好并持久化；
    /// 关闭总是成功并立即注销。失败返回 false，由设置窗口提示并回显实际状态。
    /// </summary>
    public bool TryApplyGlobalHotkeyPreference(bool enabled)
    {
        if (!TrySetGlobalHotkey(enabled))
        {
            return false;
        }

        ApplyPreferences(_preferences with { GlobalHotkeyEnabled = enabled });
        return true;
    }

    /// <summary>触发主窗既有 Closing 冲刷序列（记录冲刷、看板与窗口设置保存），不得绕过。
    /// 关闭原因在此登记（生命周期日志）：本入口＝设置页「退出悬浮中转站」；更新流先登记
    /// 自己的原因再经此关闭，故用 ??= 保留在先者。</summary>
    public void RequestApplicationExit()
    {
        _pendingExitReason ??= "用户请求退出（设置页「退出悬浮中转站」）";
        Close();
    }

    private static DesignTheme ResolveTheme(ThemePreference themeMode) =>
        DesignThemeManager.PreviewOverride is { } preview
            ? preview
            : themeMode switch
            {
                ThemePreference.Light => DesignTheme.Light,
                ThemePreference.Dark => DesignTheme.Dark,
                _ => DesignThemeManager.DetectSystemTheme()
            };

    private void ApplyThemePreference(ThemePreference themeMode)
    {
        var theme = ResolveTheme(themeMode);
        _activeDesignTheme = theme;
        DesignThemeManager.Apply(this, theme);
        DwmWindowEffects.UpdateImmersiveDarkMode(
            _windowSource?.Handle ?? 0,
            theme == DesignTheme.Dark);
        _settingsWindow?.ApplyTheme(theme);
    }

    /// <summary>
    /// 界面字体换装（自定义字体全链路）：设定进程级当前字体（null=默认），
    /// 并应用到本窗及全部存活后代窗口（Owner 链递归）——DynamicResource
    /// 引用即时跟随，无需重启；后建窗口由各自构造期的
    /// InterfaceFontManager.Apply 读当前值自应用。
    /// </summary>
    private void ApplyInterfaceFontPreference(string? interfaceFont)
    {
        InterfaceFontManager.SetOverride(interfaceFont);
        InterfaceFontManager.ApplyToWindowTree(this);
    }

    // false = 本地覆盖系统 ClientAreaAnimation 键（复用减弱动效降级路径）；
    // true = 移除覆盖恢复跟随系统。不改任何动画实现。
    private void ApplyAnimationsPreference(bool animationsEnabled)
    {
        if (animationsEnabled)
        {
            Resources.Remove(SystemParameters.ClientAreaAnimationKey);
        }
        else
        {
            Resources[SystemParameters.ClientAreaAnimationKey] = false;
        }
    }

    private async Task PersistPreferencesAsync(AppPreferences preferences)
    {
        if (_preferencesStore is null)
        {
            return;
        }

        try
        {
            await _preferencesSaveGate.WaitAsync();
            try
            {
                await _preferencesStore.SavePreferencesAsync(preferences);
            }
            finally
            {
                _preferencesSaveGate.Release();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus("设置暂未保存。");
        }
    }
}
