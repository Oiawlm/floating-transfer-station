using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FloatingTransferStation.Design;
using FloatingTransferStation.Models;
using FloatingTransferStation.Services;
using FloatingTransferStation.ViewModels;
using FloatingTransferStation.Views;

namespace FloatingTransferStation.Tests;

public sealed partial class MainWindowInteractionTests
{
    [STATestMethod]
    public void WindowResources_AreScopedToTheLightShellAndRail()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        DesignThemeManager.Apply(window, DesignTheme.Light);

        try
        {
            Assert.AreEqual(2, window.Resources.MergedDictionaries.Count);
            var source = window.Resources.MergedDictionaries[0].Source?.OriginalString;
            Assert.IsNotNull(source);
            StringAssert.EndsWith(
                source.Replace('\\', '/'),
                "Resources/MainWindowStyles.xaml");
            var theme = window.Resources.MergedDictionaries[1].Source?.OriginalString;
            Assert.IsNotNull(theme);
            StringAssert.EndsWith(
                theme.Replace('\\', '/'),
                "Resources/DesignTheme.Light.xaml");

            var shellBrush = (SolidColorBrush)window.FindResource("WindowShellBrush");
            var railBrush = (SolidColorBrush)window.FindResource("TabRailBrush");
            var cardBrush = (SolidColorBrush)window.FindResource("CardBrush");
            var shell = window.FindName("WindowShell") as Border;
            var rail = window.FindName("CategoryRail") as Border;

            Assert.AreEqual(Color.FromArgb(0xCC, 0xF7, 0xF8, 0xFA), shellBrush.Color);
            Assert.AreEqual(Color.FromRgb(0xEF, 0xF1, 0xF4), railBrush.Color);
            Assert.AreEqual(Colors.White, cardBrush.Color);
            Assert.IsNotNull(shell);
            Assert.IsNotNull(rail);
            var shellBackground = (SolidColorBrush)shell.Background;
            Assert.IsTrue(
                shellBackground.Color == shellBrush.Color ||
                shellBackground.Color == ((SolidColorBrush)window.FindResource("WindowShellOpaqueBrush")).Color,
                "壳背景应为 Mica 表面色或材质不可用时的不透明回退色。");
            Assert.AreSame(railBrush, rail.Background);
        }
        finally
        {
            DesignThemeManager.Apply(window, DesignTheme.Light);
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ActiveCategoryFeedback_UsesLockedInterruptibleOpacityTransition()
    {
        var behavior = typeof(MainWindow).Assembly.GetType(
            "FloatingTransferStation.Views.CategoryFeedbackAnimation");
        Assert.IsNotNull(behavior);
        var duration = behavior.GetField(
            "TransitionDuration",
            BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        var handoff = behavior.GetField(
            "AnimationHandoffBehavior",
            BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        var factory = behavior.GetMethod(
            "CreateOpacityAnimation",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.IsNotNull(factory);

        var animation = factory.Invoke(null, [0.25d, 1d]) as DoubleAnimation;

        Assert.IsNotNull(animation);
        Assert.AreEqual(TimeSpan.FromMilliseconds(120), duration);
        Assert.AreEqual(HandoffBehavior.SnapshotAndReplace, handoff);
        Assert.AreEqual(0.25d, animation.From);
        Assert.AreEqual(1d, animation.To);
        Assert.IsTrue(animation.Duration.HasTimeSpan);
        Assert.AreEqual(TimeSpan.FromMilliseconds(120), animation.Duration.TimeSpan);
        Assert.AreEqual(FillBehavior.Stop, animation.FillBehavior);
        // 2026-11-08 视觉语言收敛（A1/A2）：时长锚 FadeVisibilityMs、缓动收编进
        // FadeAnimation 单点实例——不再锁定旧 CubicEase 实现类型，改锁「与通用
        // 减速曲线同实例＋#41 边界口径（入场前半程快速推进）」。
        Assert.AreSame(
            FadeAnimation.EnterEasing,
            animation.EasingFunction,
            "缓动必须消费 FadeAnimation.EnterEasing 单点实例（入场方向）。");
        Assert.IsNotNull(animation.EasingFunction);
        Assert.IsTrue(
            animation.EasingFunction.Ease(0.5) > 0.8,
            "入场曲线前半程应快速推进（减速曲线，契约 #41 边界口径）。");
    }

    [STATestMethod]
    public void ActiveCategoryFeedback_RemainsVisibleAfterEnabledAnimationCompletes()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            ExpandCategory(window, BoardCategory.Inbox);
            var (layer, marker) = FindCategoryFeedback(window, BoardCategory.Inbox);

            Assert.IsTrue(layer.HasAnimatedProperties);
            Assert.IsTrue(marker.HasAnimatedProperties);
            PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(180));

            Assert.AreEqual(1d, layer.Opacity, 0.001);
            Assert.AreEqual(1d, marker.Opacity, 0.001);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategoryFeedback_WithImageContentStartsBeforeListLayout()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        for (var index = 0; index < 3; index++)
        {
            var path = Path.Combine(directory.Root, $"feedback-{index}.png");
            WritePng(path, width: 2, height: 2);
            board.AddImage(
                Guid.NewGuid(),
                $"images/feedback-{index}.png",
                path);
        }

        var window = CreateWindow(directory, board);
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            EnterCategory(window, BoardCategory.Inbox);
            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);

            var (layer, marker) = FindCategoryFeedback(window, BoardCategory.Inbox);

            Assert.IsTrue(layer.HasAnimatedProperties);
            Assert.IsTrue(marker.HasAnimatedProperties);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ActiveCategoryFeedback_IsImmediateWhenSystemAnimationsAreDisabled()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var (layer, marker) = FindCategoryFeedback(window, BoardCategory.Inbox);

            Assert.IsFalse(layer.HasAnimatedProperties);
            Assert.IsFalse(marker.HasAnimatedProperties);
            Assert.AreEqual(1d, layer.Opacity);
            Assert.AreEqual(1d, marker.Opacity);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ActiveCategoryFeedback_ClearsRunningTransitionWhenSystemAnimationsAreDisabled()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            var (layer, marker) = FindCategoryFeedback(window, BoardCategory.Inbox);
            ExpandCategory(window, BoardCategory.Inbox);
            Assert.IsTrue(layer.HasAnimatedProperties);
            Assert.IsTrue(marker.HasAnimatedProperties);

            window.Resources[SystemParameters.ClientAreaAnimationKey] = false;
            CompleteLayout(window);

            Assert.IsFalse(layer.HasAnimatedProperties);
            Assert.IsFalse(marker.HasAnimatedProperties);
            Assert.AreEqual(1d, layer.Opacity);
            Assert.AreEqual(1d, marker.Opacity);

            window.Resources[SystemParameters.ClientAreaAnimationKey] = true;
            CompleteLayout(window);
            Assert.IsFalse(layer.HasAnimatedProperties);
            Assert.IsFalse(marker.HasAnimatedProperties);
            Assert.AreEqual(1d, layer.Opacity);
            Assert.AreEqual(1d, marker.Opacity);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategoryTab_MouseClickSwitchesOnlyTheDefaultCaptureMarker()
    {
        using var directory = new TestDirectory();
        var state = new DefaultCaptureCategoryState();
        var window = CreateWindow(directory, new BoardService(), state);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Reference);
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var customer = viewModel.Categories.Single(
                category => category.Category == BoardCategory.CustomerOriginal);
            var customerTab = FindCategoryTab(window, customer);

            customerTab.RaiseEvent(NewMouseButtonEventArgs(
                UIElement.MouseLeftButtonUpEvent,
                customerTab));
            CompleteLayout(window);

            Assert.AreEqual(BoardCategory.CustomerOriginal, state.Current);
            Assert.AreEqual(BoardCategory.Reference, viewModel.ActivePanel!.Category);
            Assert.AreEqual(1, viewModel.Categories.Count(category => category.IsDefaultCapture));
            Assert.AreSame(customer, viewModel.DefaultCapturePanel);

            var markerStyle = (Style)window.FindResource("CategoryDefaultMarkerStyle");
            foreach (var category in viewModel.Categories)
            {
                var tab = FindCategoryTab(window, category);
                // 2026-11-05 W2 重设计：标记改为单段圆弧紫色圆环（原三同心圆靶心）；
                // 2026-11-07 #56 修订改双态环语法——内容桶恒环（默认接收紫、另一灰）、
                // 记录/启动无环（None）。
                var marker = FindDescendants<System.Windows.Shapes.Path>(tab)
                    .Single(candidate => ReferenceEquals(candidate.Style, markerStyle));
                StringAssert.Contains(marker.Data.ToString(), "A8,8");
                Assert.AreEqual(1.25d, marker.StrokeThickness);
                Assert.AreEqual(
                    category.DefaultMarkerState == DefaultMarkerState.None ? 0d : 1d,
                    marker.Opacity,
                    $"{category.Category} 环态＝{category.DefaultMarkerState}。");
            }
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategoryTab_ContentBucketTabsAlwaysRingPurpleOrGray()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var markerStyle = (Style)window.FindResource("CategoryDefaultMarkerStyle");
            var accent = window.FindResource("AccentBrush");
            var secondary = window.FindResource("SecondaryTextBrush");

            foreach (var category in viewModel.Categories.Where(
                         candidate => BoardCategoryCatalog.IsContentBucket(candidate.Category)))
            {
                var marker = FindDescendants<System.Windows.Shapes.Path>(FindCategoryTab(window, category))
                    .Single(candidate => ReferenceEquals(candidate.Style, markerStyle));
                Assert.AreEqual(1d, marker.Opacity, "内容桶恒有环（单击即可设默认接收＝具备落点能力）。");
                Assert.AreSame(
                    category.IsDefaultCapture ? accent : secondary,
                    marker.Stroke,
                    category.IsDefaultCapture ? "默认接收＝紫（Active）。" : "另一内容桶＝灰（Inactive）。");
            }
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategoryTab_RecordsAndLauncherTabsNeverRing()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var markerStyle = (Style)window.FindResource("CategoryDefaultMarkerStyle");

            foreach (var category in viewModel.Categories.Where(
                         candidate => !BoardCategoryCatalog.IsContentBucket(candidate.Category)))
            {
                Assert.AreEqual(
                    DefaultMarkerState.None,
                    category.DefaultMarkerState,
                    "记录/启动永不具备落点能力（#4/#30）。");
                var marker = FindDescendants<System.Windows.Shapes.Path>(FindCategoryTab(window, category))
                    .Single(candidate => ReferenceEquals(candidate.Style, markerStyle));
                Assert.AreEqual(
                    0d,
                    marker.Opacity,
                    "记录/启动无环——灰环会被误读为「有能力未启用」＝噪音。");
            }
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void WindowShell_ClipsAllCornersToTheDwmRadiusWithShellTint()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            var panel = (Grid)window.FindName("PanelContentHost");
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1d;
            CompleteLayout(window);

            var shell = (Border)window.FindName("WindowShell");
            var width = (int)Math.Ceiling(shell.ActualWidth);
            var height = (int)Math.Ceiling(shell.ActualHeight);
            var bitmap = new RenderTargetBitmap(
                width,
                height,
                96,
                96,
                PixelFormats.Pbgra32);
            bitmap.Render(shell);
            var stride = width * 4;
            var pixels = new byte[stride * height];
            bitmap.CopyPixels(pixels, stride, 0);

            byte AlphaAt(int x, int y) => pixels[(y * stride) + (x * 4) + 3];

            // 四角统一按 DWM 半径裁剪；角部采样取最外像素避开抗锯齿边缘。
            // 壳表面为 Mica 半透明色或材质不可用时的不透明回退。
            var topLeftAlpha = AlphaAt(0, 0);
            var topRightAlpha = AlphaAt(width - 1, 0);
            var bottomLeftAlpha = AlphaAt(0, height - 1);
            var bottomRightAlpha = AlphaAt(width - 1, height - 1);
            Assert.IsTrue(
                topLeftAlpha <= 16,
                $"The exposed top-left corner must stay transparent; alpha was {topLeftAlpha}.");
            Assert.IsTrue(
                bottomLeftAlpha <= 16,
                $"The exposed bottom-left corner must stay transparent; alpha was {bottomLeftAlpha}.");
            Assert.IsTrue(
                topRightAlpha <= 16,
                $"The exposed top-right corner must stay transparent; alpha was {topRightAlpha}.");
            Assert.IsTrue(
                bottomRightAlpha <= 16,
                $"The exposed bottom-right corner must stay transparent; alpha was {bottomRightAlpha}.");
            Assert.IsTrue(
                AlphaAt(width / 2, 2) >= 180,
                $"The shell surface must paint a visible tint; alpha was {AlphaAt(width / 2, 2)}.");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void WindowShell_UsesGlassChromeWithoutLayeredTransparency()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var shell = (Border)window.FindName("WindowShell");
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window);

            Assert.IsFalse(window.AllowsTransparency, "Mica 壳应弃用分层窗口透明。");
            Assert.IsNotNull(chrome);
            Assert.AreEqual(new Thickness(-1), chrome.GlassFrameThickness);
            Assert.AreEqual(0d, chrome.CaptionHeight);
            Assert.AreEqual(
                new CornerRadius(FloatingTransferStation.Design.DesignTokens.DwmCornerRadius),
                shell.CornerRadius);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void BoardList_UsesPixelScrollingWithRecyclingVirtualization()
    {
        using var directory = new TestDirectory();
        var paths = AppPaths.ForTests(directory.Root);
        var store = new LocalStore(paths, new AtomicTextWriter());
        var board = new BoardService();
        var normalizer = new ImageNormalizer(paths.ImagesDirectory);
        var operationGate = new BoardOperationGate();
        var clipboard = new ClipboardCaptureService(
            new NeverReadClipboardReader(),
            normalizer,
            board,
            store,
            _ => { },
            operationGate: operationGate);
        var window = new MainWindow(
            board,
            store,
            WindowSettings.Default,
            clipboard,
            new BoardMutationService(board, store, _ => { }, operationGate),
            new DragPayloadService(),
            new ExternalDropPayloadReader(new WindowsDataImageReader()),
            new ExternalDropImportService(
                normalizer,
                board,
                store,
                _ => { },
                operationGate));

        try
        {
            var list = (ListBox)window.FindName("BoardList");

            Assert.IsTrue(ScrollViewer.GetCanContentScroll(list));
            Assert.AreEqual(ScrollUnit.Pixel, VirtualizingPanel.GetScrollUnit(list));
            Assert.IsTrue(VirtualizingPanel.GetIsVirtualizing(list));
            Assert.AreEqual(
                VirtualizationMode.Recycling,
                VirtualizingPanel.GetVirtualizationMode(list));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Header_HasDedicatedDragAndHoverActionRegions()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var dragRegion = window.FindName("HeaderDragRegion") as Thumb;
            var actionRegion = window.FindName("HeaderActionRegion") as Border;
            var actions = window.FindName("HeaderActions") as StackPanel;
            var reset = window.FindName("ResetWindowButton") as Button;
            var delete = window.FindName("DeleteContentButton") as Button;

            Assert.IsNotNull(dragRegion);
            Assert.IsNotNull(actionRegion);
            Assert.IsNotNull(actions);
            Assert.IsNotNull(reset);
            Assert.IsNotNull(delete);
            Assert.AreEqual(112d, dragRegion.Width);
            Assert.AreEqual(Cursors.SizeNS, dragRegion.Cursor);
            Assert.AreEqual(Cursors.Arrow, actionRegion.Cursor);
            Assert.AreEqual(0, Grid.GetColumn(dragRegion));
            Assert.AreEqual(1, Grid.GetColumn(actionRegion));
            Assert.AreEqual(0d, actions.Opacity);
            Assert.IsFalse(actions.IsHitTestVisible);
            Assert.IsFalse(delete.IsEnabled);

            InvokePrivate(
                window,
                "HeaderActionRegion_MouseEnter",
                actionRegion,
                NewMouseEventArgs());

            Assert.AreEqual(1d, actions.Opacity);
            Assert.IsTrue(actions.IsHitTestVisible);

            InvokePrivate(
                window,
                "HeaderActionRegion_MouseLeave",
                actionRegion,
                NewMouseEventArgs());

            Assert.AreEqual(0d, actions.Opacity);
            Assert.IsFalse(actions.IsHitTestVisible);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Header_DragAndActionRegionsHaveNonOverlappingHitBounds()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var dragRegion = (Thumb?)window.FindName("HeaderDragRegion");
            var actionRegion = (Border?)window.FindName("HeaderActionRegion");
            Assert.IsNotNull(dragRegion);
            Assert.IsNotNull(actionRegion);

            var dragBounds = dragRegion.TranslatePoint(new Point(), window);
            var actionBounds = actionRegion.TranslatePoint(new Point(), window);
            Assert.IsTrue(
                dragBounds.X + dragRegion.ActualWidth <= actionBounds.X + 0.01,
                $"Header regions overlap: drag right={dragBounds.X + dragRegion.ActualWidth}, action left={actionBounds.X}");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ResetAction_RestoresDefaultGeometryAndPreservesBoardViewState()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var prompt = board.AddText("保持内容", BoardCategory.Prompt);
        var store = new RecordingBoardStore(directory.Root);
        var customSettings = new WindowSettings(520, 410, 300);
        var window = CreateWindow(board, store, customSettings);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Prompt);
            CompleteLayout(window);
            var scrollState = GetPrivateField<CategoryScrollState>(window, "_scrollState");
            scrollState.Save(BoardCategory.Prompt, 87d);
            var reset = window.FindName("ResetWindowButton") as Button;
            Assert.IsNotNull(reset);

            reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            CompleteLayout(window);

            var workArea = SystemParameters.WorkArea;
            var expected = customSettings.ResetToDefault(workArea.Width, workArea.Height);
            var viewModel = (MainWindowViewModel)window.DataContext;
            DpiGeometryAssert.AreEqual(expected.PanelWidth + WindowSettings.TabWidth, window.Width, window, PixelQuantization.Single, "重置后展开宽。");
            DpiGeometryAssert.AreEqual(expected.WindowHeight, window.Height, window, PixelQuantization.Single, "重置后窗口高。");
            DpiGeometryAssert.AreEqual(workArea.Top + expected.Top, window.Top, window, PixelQuantization.Single, "重置后窗口顶。");
            DpiGeometryAssert.AreEqual(workArea.Right - window.Width, window.Left, window, PixelQuantization.Pair, "重置后右缘贴齐工作区右缘（期望含实测宽，两次量化）。");
            Assert.AreEqual(BoardCategory.Prompt, viewModel.ActivePanel!.Category);
            Assert.AreSame(prompt, board.Items(BoardCategory.Prompt).Single());
            Assert.AreEqual(87d, scrollState.GetClamped(BoardCategory.Prompt, 1000d));
            Assert.AreEqual(expected, store.LastSavedSettings);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategoryHover_WaitsForSixtyMillisecondIntentBeforeStableExpansion()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var settings = WindowSettings.Default;
        var window = CreateWindow(directory, board);

        try
        {
            var timer = GetPrivateField<DispatcherTimer>(window, "_expandIntentTimer");

            Assert.AreEqual(TimeSpan.FromMilliseconds(60), timer.Interval);
            Assert.AreEqual(WindowSettings.TabWidth, window.Width);

            EnterCategory(window, BoardCategory.Inbox);

            Assert.IsTrue(timer.IsEnabled);
            Assert.AreEqual(WindowSettings.TabWidth, window.Width);

            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);

            Assert.AreEqual(settings.PanelWidth + WindowSettings.TabWidth, window.Width);
            Assert.IsFalse(window.HasAnimatedProperties);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CollapsedHandle_ClipsRailBackgroundToDwmRoundedCorners()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var shell = (Border)window.FindName("WindowShell");
            var width = (int)Math.Ceiling(shell.ActualWidth);
            var height = (int)Math.Ceiling(shell.ActualHeight);
            var bitmap = new RenderTargetBitmap(
                width,
                height,
                96,
                96,
                PixelFormats.Pbgra32);
            bitmap.Render(shell);
            var stride = width * 4;
            var pixels = new byte[stride * height];
            bitmap.CopyPixels(pixels, stride, 0);

            byte AlphaAt(int x, int y) => pixels[(y * stride) + (x * 4) + 3];

            // 收起态同样按 DWM 半径四角裁剪；角部采样取最外像素避开抗锯齿边缘。
            Assert.IsTrue(
                AlphaAt(0, 0) <= 16,
                $"Collapsed top-left exterior must be transparent; alpha was {AlphaAt(0, 0)}.");
            Assert.IsTrue(
                AlphaAt(0, height - 1) <= 16,
                $"Collapsed bottom-left exterior must be transparent; alpha was {AlphaAt(0, height - 1)}.");
            Assert.IsTrue(
                AlphaAt(width - 1, 0) <= 16,
                $"Collapsed top-right exterior must be transparent; alpha was {AlphaAt(width - 1, 0)}.");
            Assert.IsTrue(
                AlphaAt(width / 2, 2) >= 180,
                $"Collapsed shell surface must paint a visible tint; alpha was {AlphaAt(width / 2, 2)}.");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CollapsedWindow_UsesOnlyTheDefaultCategoryNativeRowAndReleasesOtherRows()
    {
        using var directory = new TestDirectory();
        var state = new DefaultCaptureCategoryState();
        var window = CreateWindow(directory, new BoardService(), state);

        try
        {
            window.Show();
            CompleteLayout(window);
            var rowHeight = WindowSettings.Default.WindowHeight / BoardCategoryCatalog.Ordered.Count;
            var expectedTop = SystemParameters.WorkArea.Top + WindowSettings.Default.Top + (3 * rowHeight);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;

            DpiGeometryAssert.AreEqual(rowHeight, window.Height, window, PixelQuantization.Single, "收起高＝单行高。");
            DpiGeometryAssert.AreEqual(expectedTop, window.Top, window, PixelQuantization.Single, "收起顶＝工作区顶＋默认偏移＋行偏移。");
            Assert.IsTrue(GetWindowRect(handle, out var collapsedBounds));

            for (var row = 0; row < 3; row++)
            {
                var point = new NativePoint(
                    collapsedBounds.Left + (collapsedBounds.Width / 2),
                    collapsedBounds.Top - ((3 - row) * collapsedBounds.Height) +
                    (collapsedBounds.Height / 2));
                Assert.AreNotEqual(
                    handle,
                    WindowFromPoint(point),
                    $"Hidden category row {row} must not belong to the topmost station window.");
            }
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CollapsedWindow_ShowsDefaultHandleWithoutActiveFeedbackThenExpandsFullRail()
    {
        using var directory = new TestDirectory();
        var state = new DefaultCaptureCategoryState();
        var window = CreateWindow(directory, new BoardService(), state);

        try
        {
            window.Show();
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var collapsedHandle = window.FindName("CollapsedCategoryHandle") as ContentControl;
            var rail = (Border)window.FindName("CategoryRail");

            Assert.IsNotNull(collapsedHandle);
            Assert.AreEqual(Visibility.Visible, collapsedHandle.Visibility);
            Assert.AreEqual(Visibility.Hidden, rail.Visibility);
            Assert.AreSame(viewModel.DefaultCapturePanel, collapsedHandle.Content);
            Assert.IsFalse(viewModel.IsPanelExpanded);
            Assert.AreEqual(0, viewModel.Categories.Count(category => category.IsActive));
            var defaultMarkerStyle = (Style)window.FindResource("CategoryDefaultMarkerStyle");
            var activeLayerStyle = (Style)window.FindResource("CategoryActiveLayerStyle");
            var defaultMarker = FindDescendants<System.Windows.Shapes.Path>(collapsedHandle)
                .Single(candidate => ReferenceEquals(candidate.Style, defaultMarkerStyle));
            var activeLayer = FindDescendants<Border>(collapsedHandle)
                .Single(candidate => ReferenceEquals(candidate.Style, activeLayerStyle));
            Assert.AreEqual(1d, defaultMarker.Opacity);
            Assert.AreEqual(0d, activeLayer.Opacity);

            EnterCategory(window, BoardCategory.Inbox);
            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);
            CompleteLayout(window);

            Assert.AreEqual(Visibility.Hidden, collapsedHandle.Visibility);
            Assert.AreEqual(Visibility.Visible, rail.Visibility);
            Assert.IsTrue(viewModel.IsPanelExpanded);
            Assert.AreEqual(1, viewModel.Categories.Count(category => category.IsActive));
            DpiGeometryAssert.AreEqual(WindowSettings.Default.WindowHeight, window.Height, window, PixelQuantization.Single, "展开高＝窗口高。");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Close_WaitsForBlockedExternalNormalizeAndCleanupBeforeClosed()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var store = new RecordingBoardStore(directory.Root);
        var normalizer = new BlockingImageNormalizer(store.ImagesDirectory);
        var window = CreateWindow(
            board,
            store,
            WindowSettings.Default,
            new DefaultCaptureCategoryState(),
            normalizer);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalizeReturnedWhenClosed = false;
        var imageCleanupCompletedWhenClosed = false;
        window.Closed += (_, _) =>
        {
            normalizeReturnedWhenClosed = normalizer.Returned.Task.IsCompleted;
            imageCleanupCompletedWhenClosed = store.ImageDeleted.Task.IsCompleted;
            closed.TrySetResult();
        };

        try
        {
            window.Show();
            CompleteLayout(window);
            var data = new DataObject();
            data.SetData("PNG", new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            var collapsedTab = FindCollapsedCategoryTab(window);
            collapsedTab.RaiseEvent(NewDragEventArgs(data, DragDrop.DragEnterEvent, collapsedTab));
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var inboxTab = FindCategoryTab(window, viewModel.DefaultCapturePanel);

            inboxTab.RaiseEvent(NewDragEventArgs(data, DragDrop.DropEvent, inboxTab));
            PumpDispatcherUntil(window.Dispatcher, normalizer.Started.Task);

            window.Close();
            CompleteLayout(window);

            Assert.IsTrue(window.IsVisible, "The tracked external import must keep closing pending.");

            normalizer.Release();
            PumpDispatcherUntil(
                window.Dispatcher,
                Task.WhenAll(normalizer.Returned.Task, store.ImageDeleted.Task, closed.Task));

            Assert.IsTrue(normalizeReturnedWhenClosed);
            Assert.IsTrue(imageCleanupCompletedWhenClosed);
            Assert.IsNotNull(normalizer.StoredPath);
            Assert.IsFalse(File.Exists(normalizer.StoredPath));
            Assert.AreEqual(0, board.Items(BoardCategory.Inbox).Count);
        }
        finally
        {
            normalizer.Release();
            if (!normalizer.Returned.Task.IsCompleted || !store.ImageDeleted.Task.IsCompleted)
            {
                PumpDispatcherUntil(
                    window.Dispatcher,
                    Task.WhenAll(normalizer.Returned.Task, store.ImageDeleted.Task));
            }

            if (window.IsVisible)
            {
                CloseWindow(window);
            }
        }
    }

    [STATestMethod]
    public void FailedFinalSave_ReplacesCanceledTokenThenAcceptsExternalDropAndCloses()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var store = new FailingFirstSaveBoardStore(directory.Root);
        var window = CreateWindow(
            board,
            store,
            WindowSettings.Default,
            new DefaultCaptureCategoryState());
        var closeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.IsEnabledChanged += (_, eventArgs) =>
        {
            if (eventArgs.NewValue is true)
            {
                closeFailed.TrySetResult();
            }
        };

        window.Show();
        window.Close();
        PumpDispatcherUntil(window.Dispatcher, store.FirstSaveStarted.Task);
        store.FailFirstSave();
        PumpDispatcherUntil(window.Dispatcher, closeFailed.Task);

        var data = new DataObject(DataFormats.UnicodeText, "关闭失败后继续拖入");
        var collapsedTab = FindCollapsedCategoryTab(window);
        collapsedTab.RaiseEvent(NewDragEventArgs(data, DragDrop.DragEnterEvent, collapsedTab));
        CompleteLayout(window);
        var viewModel = (MainWindowViewModel)window.DataContext;
        var customer = viewModel.Categories.Single(
            category => category.Category == BoardCategory.CustomerOriginal);
        var customerTab = FindCategoryTab(window, customer);
        var drop = NewDragEventArgs(data, DragDrop.DropEvent, customerTab);
        customerTab.RaiseEvent(drop);
        PumpDispatcherUntil(window.Dispatcher, store.SuccessfulSaveCompleted.Task);

        Assert.IsTrue(window.IsEnabled);
        Assert.AreEqual(DragDropEffects.Copy, drop.Effects);
        Assert.AreEqual("关闭失败后继续拖入", board.Items(BoardCategory.CustomerOriginal).Single().Text);
        Assert.AreEqual(
            "关闭失败后继续拖入",
            store.LastPersistedSnapshot!.Items.Single().Text);

        CloseWindow(window);
    }

    [STATestMethod]
    public void CollapsedWindow_MovesToTheNewDefaultCategoryRow()
    {
        using var directory = new TestDirectory();
        var state = new DefaultCaptureCategoryState();
        var window = CreateWindow(directory, new BoardService(), state);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            var viewModel = (MainWindowViewModel)window.DataContext;
            viewModel.SetDefaultCaptureCategory(BoardCategory.CustomerOriginal);
            CollapseForSetup(window);

            var rowHeight = WindowSettings.Default.WindowHeight / BoardCategoryCatalog.Ordered.Count;
            var expectedTop = SystemParameters.WorkArea.Top + WindowSettings.Default.Top;
            DpiGeometryAssert.AreEqual(expectedTop, window.Top, window, PixelQuantization.Single, "换默认分类后收起顶。");
            DpiGeometryAssert.AreEqual(rowHeight, window.Height, window, PixelQuantization.Single, "换默认分类后收起高＝单行高。");
            Assert.AreEqual(BoardCategory.CustomerOriginal, viewModel.DefaultCapturePanel.Category);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExpandedPlacement_KeepsTheStationaryRailPointerInsideEveryGeometryUpdate()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            CompleteLayout(window);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            Assert.IsTrue(GetWindowRect(handle, out var initialBounds));
            var stationaryPointer = (
                X: initialBounds.Left + (initialBounds.Width / 2),
                Y: initialBounds.Top + (initialBounds.Height / 2));
            var observedBounds = new List<NativeRect>();

            void RecordBounds(object? sender, EventArgs eventArgs)
            {
                Assert.IsTrue(GetWindowRect(handle, out var bounds));
                observedBounds.Add(bounds);
            }

            window.LocationChanged += RecordBounds;
            window.SizeChanged += RecordBounds;
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            window.LocationChanged -= RecordBounds;
            window.SizeChanged -= RecordBounds;

            Assert.IsNotEmpty(observedBounds);
            Assert.IsTrue(
                observedBounds.All(bounds => bounds.Contains(stationaryPointer.X, stationaryPointer.Y)),
                $"A stationary pointer over the collapsed rail left the window during: {string.Join("; ", observedBounds)}");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExpandedPlacement_ChangesTheObservedWindowRectangleOnlyBetweenStableStates()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            CompleteLayout(window);
            AssertPlacementMigrationIsAtomic(window, () => ExpandCategory(window, BoardCategory.Inbox));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CollapsedPlacement_ChangesTheObservedWindowRectangleOnlyBetweenStableStates()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            AssertPlacementMigrationIsAtomic(window, () => CollapseForSetup(window));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExternalRailPlacement_ChangesTheObservedWindowRectangleOnlyBetweenStableStates()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            CompleteLayout(window);
            var data = new DataObject(DataFormats.UnicodeText, "轨道揭示的合成拖入内容");
            var collapsedTab = FindCollapsedCategoryTab(window);

            AssertPlacementMigrationIsAtomic(window, () =>
                collapsedTab.RaiseEvent(NewDragEventArgs(data, DragDrop.DragEnterEvent, collapsedTab)));

            Assert.IsTrue(((MainWindowViewModel)window.DataContext).IsExternalDropRailVisible);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    /// <summary>
    /// 契约 #12 例外通道（R12 peek，Issue #353）：经唯一窗口矩形动画服务
    /// WindowPlacementAnimator 的连续迁移允许中间矩形，本测试锁定例外条款的可判定
    /// 语义——① 逐帧单调且介于初终态之间、Top/尺寸恒不变、终态唯一（末帧精确落
    /// 终态）且完成回调恰一次；② 单一权威：动画期间 ApplyPlacement 先取消动画
    /// （到达终态）再应用，取消不回调完成、后续帧不再应用；③ 可中断可重定向：
    /// Redirect 捕获当前实时进度为新起点（禁原点重放）、时长按剩余距离比例重映射
    /// （封顶原时长）。注入手动时钟逐帧驱动（减动效退化＝不进入本通道，由
    /// EdgePeek_ReducedMotionCollapsesDirectlyToTerminalState 锁定）。
    /// </summary>
    [STATestMethod]
    public void PlacementAnimation_SingleAuthorityMonotonicTerminalUnique()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            Assert.IsTrue(GetWindowRect(handle, out var startRect));
            var start = new PhysicalRectangle(
                startRect.Left,
                startRect.Top,
                startRect.Right,
                startRect.Bottom);
            var shift = 96;
            var forward = start with { Left = start.Left + shift, Right = start.Right + shift };
            var clock = new ManualPlacementAnimationClock();
            var animator = new WindowPlacementAnimator(handle, clock);
            // 注册进窗口的矩形权威位：ApplyPlacement 的「先取消动画」仲裁对本实例
            // 生效（单一权威的完整闭环，否则测试自建 animator 游离在窗口账本之外）。
            SetPrivateField(window, "_edgePeekAnimator", animator);
            // 起始账本快照：动画帧移动 HWND 时 WPF 的 Left/Top DP 随 WM_MOVE 同步
            // （中段读 window.Left 拿到的是飞行中位置）——段②的新放置以快照为准。
            var ledgerAtStart = new WindowPlacement(window.Left, window.Top, window.Width, window.Height);

            // ① 连续受控迁移：收缩方向的加速出场段。
            var completed = 0;
            var observedLefts = new List<int>();
            animator.Begin(
                start,
                forward,
                DesignTokens.NormalDurationMs,
                FadeAnimation.ExitEasing,
                onCompleted: () => completed++);
            for (var t = 8; t < DesignTokens.NormalDurationMs; t += 8)
            {
                clock.AdvanceTo(t);
                Assert.IsTrue(GetWindowRect(handle, out var frame));
                observedLefts.Add(frame.Left);
                Assert.IsTrue(
                    frame.Left >= start.Left && frame.Left <= forward.Left,
                    $"中间帧 Left={frame.Left} 越出 [{start.Left},{forward.Left}]。");
                Assert.AreEqual(startRect.Top, frame.Top, 1, "平移动画 Top 恒不变。");
                Assert.AreEqual(startRect.Width, frame.Width, 1, "平移动画尺寸恒不变。");
                Assert.AreEqual(startRect.Height, frame.Height, 1);
            }

            clock.AdvanceTo(DesignTokens.NormalDurationMs);
            Assert.AreEqual(1, completed, "完成回调恰一次。");
            Assert.IsTrue(GetWindowRect(handle, out var terminalRect));
            Assert.AreEqual(forward.Left, terminalRect.Left, 0, "末帧精确落在唯一终态。");
            CollectionAssert.AreEqual(
                observedLefts.OrderBy(left => left).ToArray(),
                observedLefts.ToArray(),
                "帧序列向终态单调。");

            // ② 单一权威：动画期间 ApplyPlacement 先取消（到达终态）再应用新放置。
            var canceledSegmentCompletions = 0;
            animator.Begin(
                forward,
                start,
                DesignTokens.NormalDurationMs,
                FadeAnimation.EnterEasing,
                onCompleted: () => canceledSegmentCompletions++);
            clock.AdvanceTo(DesignTokens.NormalDurationMs + 40);
            Assert.IsTrue(animator.IsRunning, "前置：第二段动画在途。");
            InvokePrivate(window, "ApplyPlacement", ledgerAtStart);
            Assert.IsFalse(animator.IsRunning, "单一权威：ApplyPlacement 取消在途动画。");
            Assert.AreEqual(0, canceledSegmentCompletions, "取消路径不回调完成。");
            Assert.IsTrue(GetWindowRect(handle, out var appliedRect));
            Assert.AreEqual(
                start.Left,
                appliedRect.Left,
                1,
                "取消（到达终态）后新放置立即生效。");
            clock.AdvanceTo(DesignTokens.NormalDurationMs + 80);
            Assert.IsTrue(GetWindowRect(handle, out var afterCancel));
            Assert.AreEqual(appliedRect.Left, afterCancel.Left, 0, "取消后不再应用后续帧。");

            // ③ 重定向禁原点重放：start→forward 中段重定向回 start，新段起点＝当前
            // 实时进度（不回到本段原点 start 也不跳终态）、时长按剩余距离比例重映射。
            var redirectCompletions = 0;
            animator.Begin(
                start,
                forward,
                DesignTokens.SlowDurationMs,
                FadeAnimation.EnterEasing,
                onCompleted: () => redirectCompletions++);
            clock.AdvanceTo(DesignTokens.NormalDurationMs + 120 + DesignTokens.SlowDurationMs / 2);
            Assert.IsTrue(GetWindowRect(handle, out var midFlight));
            Assert.IsTrue(
                midFlight.Left > start.Left && midFlight.Left < forward.Left,
                $"前置：重定向发生在中段（Left={midFlight.Left}）。");
            animator.Redirect(
                start,
                DesignTokens.SlowDurationMs,
                FadeAnimation.ExitEasing,
                onCompleted: () => redirectCompletions++);
            clock.AdvanceTo(DesignTokens.NormalDurationMs + 120 + DesignTokens.SlowDurationMs / 2 + 20);
            Assert.IsTrue(GetWindowRect(handle, out var afterRedirect));
            Assert.IsTrue(
                afterRedirect.Left <= midFlight.Left && afterRedirect.Left > start.Left,
                $"重定向后从当前进度 {midFlight.Left} 反转（观测 {afterRedirect.Left}），禁原点重放。");
            clock.AdvanceTo(DesignTokens.NormalDurationMs + 120 + 2 * DesignTokens.SlowDurationMs);
            Assert.AreEqual(1, redirectCompletions, "重定向段完成恰一次（原段回调被替换）。");
            Assert.IsTrue(GetWindowRect(handle, out var redirectTerminal));
            Assert.AreEqual(start.Left, redirectTerminal.Left, 0, "重定向终态唯一。");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    private const int WmWindowPosChanged = 0x0047;

    /// <summary>
    /// 置顶保持回归：Topmost 属性只在 HWND 创建时写入一次，此后出现的其他置顶窗口
    /// 会排到面板上方。窗口必须能重申 HWND_TOPMOST——被降级后重申调用要能把窗口
    /// 抬回置顶层，且不移动、不改大小。
    /// </summary>
    [STATestMethod]
    public void Topmost_ReassertedAfterBeingDemoted()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var timer = GetPrivateField<DispatcherTimer>(window, "_topmostTimer");

            Assert.IsTrue(IsWindowTopmost(handle), "主窗显示后应处于置顶层。");
            Assert.AreEqual(TimeSpan.FromSeconds(2), timer.Interval);
            Assert.IsTrue(timer.IsEnabled, "置顶重申计时器应随窗口源创建启动。");

            // 模拟被其他软件挤出置顶带：手动降级，再依赖重申机制恢复。
            Assert.IsTrue(SetWindowPos(
                handle,
                HwndNotopmost,
                0,
                0,
                0,
                0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoMove | NativeMethods.SwpNoActivate));
            Assert.IsFalse(IsWindowTopmost(handle), "前置条件：手动降级后应不在置顶层。");
            Assert.IsTrue(GetWindowRect(handle, out var boundsBeforeReassert));

            InvokePrivate(window, "ReassertTopmost");

            Assert.IsTrue(IsWindowTopmost(handle), "重申后窗口必须回到置顶层。");
            Assert.IsTrue(GetWindowRect(handle, out var boundsAfterReassert));
            Assert.AreEqual(boundsBeforeReassert.Left, boundsAfterReassert.Left);
            Assert.AreEqual(boundsBeforeReassert.Top, boundsAfterReassert.Top);
            Assert.AreEqual(boundsBeforeReassert.Width, boundsAfterReassert.Width);
            Assert.AreEqual(boundsBeforeReassert.Height, boundsAfterReassert.Height);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    /// <summary>
    /// 迁移原子性契约：一次面板状态迁移中，系统实际应用的每一个窗口矩形都必须等于初始或
    /// 终态矩形（四边各 ≤1px）。观察点同时挂 LocationChanged/SizeChanged 与测试侧
    /// WM_WINDOWPOSCHANGED 钩子：后者覆盖纯尺寸中间态（不触发 LocationChanged）的矩形。
    /// </summary>
    private static void AssertPlacementMigrationIsAtomic(MainWindow window, Action migrate)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        Assert.IsTrue(GetWindowRect(handle, out var initialBounds));
        var observedBounds = new List<NativeRect>();

        void RecordBounds(object? sender, EventArgs eventArgs)
        {
            Assert.IsTrue(GetWindowRect(handle, out var bounds));
            observedBounds.Add(bounds);
        }

        nint RecordAppliedRectangle(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == WmWindowPosChanged)
            {
                RecordBounds(null, EventArgs.Empty);
            }

            return 0;
        }

        var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
        Assert.IsNotNull(source);
        source.AddHook(RecordAppliedRectangle);
        window.LocationChanged += RecordBounds;
        window.SizeChanged += RecordBounds;
        try
        {
            migrate();
            CompleteLayout(window);
        }
        finally
        {
            window.LocationChanged -= RecordBounds;
            window.SizeChanged -= RecordBounds;
            source.RemoveHook(RecordAppliedRectangle);
        }

        Assert.IsTrue(GetWindowRect(handle, out var finalBounds));
        Assert.IsNotEmpty(observedBounds, "The migration must apply at least one window rectangle change.");
        var unexpected = observedBounds
            .Where(bounds =>
                !MatchesStableRectangle(bounds, initialBounds) &&
                !MatchesStableRectangle(bounds, finalBounds))
            .ToList();
        Assert.IsEmpty(
            unexpected,
            $"Every applied window rectangle must be the initial {initialBounds} or the terminal {finalBounds}; " +
            $"unexpected intermediates: [{string.Join("; ", unexpected)}]; " +
            $"all observed: [{string.Join("; ", observedBounds)}].");

        // 终态物理边缘必须与 DIP 账本换算一致：迁移取整不产生锚定边（含右缘裁切）漂移。
        var compositionTarget = source.CompositionTarget;
        Assert.IsNotNull(compositionTarget);
        var transform = compositionTarget.TransformToDevice;
        Assert.AreEqual(
            (int)Math.Round(window.Left * transform.M11),
            finalBounds.Left,
            "The applied left edge must match the DIP ledger without rounding drift.");
        Assert.AreEqual(
            (int)Math.Round(window.Top * transform.M22),
            finalBounds.Top,
            "The applied top edge must match the DIP ledger without rounding drift.");
        Assert.AreEqual(
            (int)Math.Round((window.Left + window.Width) * transform.M11),
            finalBounds.Right,
            "The applied right edge must match the DIP ledger without rounding drift.");
        Assert.AreEqual(
            (int)Math.Round((window.Top + window.Height) * transform.M22),
            finalBounds.Bottom,
            "The applied bottom edge must match the DIP ledger without rounding drift.");
    }

    private static bool MatchesStableRectangle(NativeRect observed, NativeRect stable) =>
        Math.Abs(observed.Left - stable.Left) <= 1 &&
        Math.Abs(observed.Top - stable.Top) <= 1 &&
        Math.Abs(observed.Right - stable.Right) <= 1 &&
        Math.Abs(observed.Bottom - stable.Bottom) <= 1;

    [STATestMethod]
    public void BoardList_HasOneRecycledListAndNonLayoutInsertionIndicator()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var list = (ListBox)window.FindName("BoardList");
            var indicator = window.FindName("InsertionIndicator") as Border;
            Assert.IsNotNull(indicator);
            var indicatorParent = VisualTreeHelper.GetParent(indicator);

            Assert.AreEqual(1, FindDescendants<ListBox>(window).Count());
            Assert.AreEqual(2d, indicator.Height);
            Assert.IsFalse(indicator.IsHitTestVisible);
            Assert.AreEqual(Visibility.Collapsed, indicator.Visibility);
            Assert.IsInstanceOfType(indicatorParent, typeof(Canvas));
            Assert.AreEqual(Grid.GetRow(list), Grid.GetRow((Canvas)indicatorParent));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void TextCard_ReservesFixedTwoColumnOperationGrid()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText(new string('x', 240));
        var window = CreateWindow(directory, board);
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var list = (ListBox)window.FindName("BoardList");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.IsNotNull(container);
            var buttons = FindDescendants<Button>(container)
                .Where(candidate => ReferenceEquals(candidate.Tag, item))
                .ToArray();
            // 1.28.0 起备注交互条两枚按钮（点击面/添加备注钮）同以条目为 Tag；
            // 右上操作条 1.29.0 起四枚（备注/置顶/选择/删除，#19 矩阵扩展备注钮行），
            // 1.41.0 起追加 AI 整理钮（#16/#19 修订：基座网格＋追加行网格），
            // Issue #240 起追加行右格插件动作钮（入口自左半右键迁入）。
            Assert.HasCount(7, buttons);
            var pinButton = buttons.Single(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.TogglePinCommand));
            var selectionButton = buttons.Single(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.ToggleSelectionCommand));
            var deleteButton = buttons.Single(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.DeleteCardCommand));
            var aiButton = buttons.Single(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.AiOrganizeCommand));
            var pluginActionsButton = buttons.Single(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.PluginActionsCommand));
            Assert.HasCount(2, buttons.Where(
                candidate => Equals(candidate.CommandParameter, CardGestureZones.NoteStripCommand)));
            var noteButton = buttons.Single(candidate => candidate.Name == "CardOperationNoteButton");
            var contentGrid = pinButton.Parent as Grid;
            var text = FindDescendants<TextBlock>(container)
                .Single(candidate => candidate.Text == item.Text);

            // 1.30.0 添加备注钮（操作网格右下格 (1,1)，Issue #103）：聊天气泡图标、
            // 30×30、基态塌缩（Visibility=Collapsed——格子固定预留、可见性塌缩）、
            // 未悬停不可命中。
            Assert.AreEqual(30d, noteButton.Width);
            Assert.AreEqual(30d, noteButton.Height);
            Assert.AreEqual(0d, noteButton.Opacity);
            Assert.IsFalse(noteButton.IsHitTestVisible);
            Assert.AreEqual(Visibility.Collapsed, noteButton.Visibility, "备注钮基态必须塌缩（非纯 Opacity 隐藏）。");
            Assert.IsInstanceOfType(noteButton.Content, typeof(Viewbox));
            // 基态 Collapsed 不参与 Measure、模板未展开——图标几何走逻辑树断言
            //（Viewbox.Child），模板展开后的视觉断言由激活态测试覆盖。
            Assert.IsInstanceOfType(((Viewbox)noteButton.Content).Child, typeof(System.Windows.Shapes.Path));
            Assert.AreEqual("添加备注", noteButton.ToolTip);
            Assert.AreEqual("备注", System.Windows.Automation.AutomationProperties.GetName(noteButton));
            // 1.41.0 AI 整理钮（追加行左格 (2,0)）：30×30、基态塌缩、未悬停不可命中，
            // 意图参数 AiOrganizeCommand；可见性矩阵由 CardAi 测试文件锁定。
            Assert.AreEqual("CardOperationAiOrganizeButton", aiButton.Name);
            Assert.AreEqual(30d, aiButton.Width);
            Assert.AreEqual(30d, aiButton.Height);
            Assert.AreEqual(0d, aiButton.Opacity);
            Assert.IsFalse(aiButton.IsHitTestVisible);
            Assert.AreEqual(Visibility.Collapsed, aiButton.Visibility, "AI 钮基态必须塌缩（非纯 Opacity 隐藏）。");
            Assert.AreEqual("AI 整理", aiButton.ToolTip);
            Assert.AreEqual("AI 整理", System.Windows.Automation.AutomationProperties.GetName(aiButton));
            Assert.IsTrue(aiButton.IsEnabled, "忙态防点击穿透：按钮恒不禁用（防抖在入口守卫）。");
            Assert.AreEqual(30d, pinButton.Width);
            Assert.AreEqual(30d, pinButton.Height);
            Assert.AreEqual(0d, pinButton.Opacity);
            Assert.IsFalse(pinButton.IsHitTestVisible);
            Assert.AreEqual(Visibility.Visible, pinButton.Visibility);
            Assert.IsInstanceOfType(pinButton.Content, typeof(Viewbox));
            Assert.IsNotNull(FindDescendant<System.Windows.Shapes.Path>(pinButton));
            Assert.AreEqual(30d, selectionButton.Width);
            Assert.AreEqual(30d, selectionButton.Height);
            Assert.AreEqual(30d, deleteButton.Width);
            Assert.AreEqual(30d, deleteButton.Height);
            Assert.AreEqual(0d, deleteButton.Opacity);
            Assert.IsFalse(deleteButton.IsHitTestVisible);
            Assert.AreEqual("删除（左键可撤销，右键永久）", deleteButton.ToolTip);
            Assert.IsNotNull(contentGrid);
            // 1.18.0 对半分区：命中层两列 * /* 各占一半；右半（Tag=
            // CardGestureZones.OperationsZone）右上角保留按钮网格（1.30.0 起固定
            // 两列 × 按钮行、列与按钮行绝对 30，行间 4 DIP 间隔行，行优先序
            // 选择|删除|置顶|备注，Issue #103；按钮隐藏时格子留空不漂移）；
            // 内容视觉层全宽在命中层之下（无 Tag，指针命中总落在命中层上）。
            Assert.AreEqual(2, contentGrid.ColumnDefinitions.Count);
            Assert.AreEqual(new GridLength(30), contentGrid.ColumnDefinitions[0].Width);
            Assert.AreEqual(new GridLength(30), contentGrid.ColumnDefinitions[1].Width);
            Assert.AreEqual(3, contentGrid.RowDefinitions.Count);
            Assert.AreEqual(new GridLength(30), contentGrid.RowDefinitions[0].Height);
            Assert.AreEqual(new GridLength(4), contentGrid.RowDefinitions[1].Height);
            Assert.AreEqual(new GridLength(30), contentGrid.RowDefinitions[2].Height);
            Assert.AreEqual(0, Grid.GetRow(selectionButton));
            Assert.AreEqual(0, Grid.GetColumn(selectionButton));
            Assert.AreEqual(0, Grid.GetRow(deleteButton));
            Assert.AreEqual(1, Grid.GetColumn(deleteButton));
            Assert.AreEqual(2, Grid.GetRow(pinButton));
            Assert.AreEqual(0, Grid.GetColumn(pinButton));
            Assert.AreEqual(2, Grid.GetRow(noteButton));
            Assert.AreEqual(1, Grid.GetColumn(noteButton));
            // 1.41.0 起右列为垂直 StackPanel（基座网格＋AI 追加行网格）：右上锚定
            // 移至 StackPanel（对齐唯一来源），基座网格在等宽栈内拉伸填充。
            var operationsStack = contentGrid.Parent as StackPanel;
            Assert.IsNotNull(operationsStack);
            Assert.AreEqual(Orientation.Vertical, operationsStack.Orientation);
            Assert.AreEqual(HorizontalAlignment.Right, operationsStack.HorizontalAlignment);
            Assert.AreEqual(VerticalAlignment.Top, operationsStack.VerticalAlignment);
            Assert.AreEqual(HorizontalAlignment.Stretch, contentGrid.HorizontalAlignment);
            var appendRow = aiButton.Parent as Grid;
            Assert.IsNotNull(appendRow);
            Assert.AreEqual(2, appendRow.ColumnDefinitions.Count);
            Assert.AreEqual(new GridLength(30), appendRow.ColumnDefinitions[0].Width);
            Assert.AreEqual(new GridLength(30), appendRow.ColumnDefinitions[1].Width);
            Assert.HasCount(1, appendRow.RowDefinitions);
            Assert.AreEqual(new GridLength(30), appendRow.RowDefinitions[0].Height);
            Assert.AreEqual(0, Grid.GetRow(aiButton));
            Assert.AreEqual(0, Grid.GetColumn(aiButton), "AI 钮占追加行左格。");
            // Issue #240 插件动作钮（追加行右格 (2,1)）：30×30、基态塌缩、未悬停
            // 不可命中，意图参数 PluginActionsCommand；可见性矩阵由 CardGestures
            // 插件钮测试锁定（悬停 ∧ 文字卡 ∧ 目录存在已启用动作）。
            Assert.AreEqual("CardOperationPluginActionsButton", pluginActionsButton.Name);
            Assert.AreEqual(30d, pluginActionsButton.Width);
            Assert.AreEqual(30d, pluginActionsButton.Height);
            Assert.AreEqual(0d, pluginActionsButton.Opacity);
            Assert.IsFalse(pluginActionsButton.IsHitTestVisible);
            Assert.AreEqual(Visibility.Collapsed, pluginActionsButton.Visibility, "插件钮基态必须塌缩（非纯 Opacity 隐藏）。");
            Assert.AreEqual("插件动作", pluginActionsButton.ToolTip);
            Assert.AreEqual("插件动作", System.Windows.Automation.AutomationProperties.GetName(pluginActionsButton));
            Assert.IsTrue(pluginActionsButton.IsEnabled, "按钮恒不禁用（点击守卫在入口，禁用元素不可命中会穿透成选择手势）。");
            Assert.AreSame(appendRow, pluginActionsButton.Parent, "插件钮必须落在 AI 追加行网格。");
            Assert.AreEqual(0, Grid.GetRow(pluginActionsButton));
            Assert.AreEqual(1, Grid.GetColumn(pluginActionsButton), "插件钮占追加行右格 (2,1)。");
            Assert.AreEqual(appendRow.Parent, operationsStack, "追加行与基座网格同属右列 StackPanel。");
            var operationsZone = operationsStack.Parent as Grid;
            Assert.IsNotNull(operationsZone);
            Assert.AreEqual(CardGestureZones.OperationsZone, operationsZone.Tag as string);
            var hitLayer = operationsZone.Parent as Grid;
            Assert.IsNotNull(hitLayer);
            Assert.AreEqual(2, hitLayer.ColumnDefinitions.Count);
            Assert.AreEqual(new GridLength(1, GridUnitType.Star), hitLayer.ColumnDefinitions[0].Width);
            Assert.AreEqual(new GridLength(1, GridUnitType.Star), hitLayer.ColumnDefinitions[1].Width);
            Assert.AreEqual(1, Grid.GetColumn(operationsZone));
            var contentZone = FindDescendants<Grid>(container)
                .Single(candidate => Equals(candidate.Tag as string, CardGestureZones.ContentZone));
            Assert.AreEqual(0, Grid.GetColumn(contentZone));
            Assert.IsNull((text.Parent as Grid)?.Tag, "内容视觉层不得携带命中标记（命中总落在命中层）。");
            Assert.AreEqual(14d, text.FontSize);
            Assert.AreEqual(19d, text.LineHeight);
            // 1.28.0 起限高 MaxHeight 上移到 TrimAwareTextBlock 承载元素（唯一来源）。
            Assert.AreEqual(
                95d,
                text.Parent is FloatingTransferStation.Controls.TrimAwareTextBlock host
                    ? host.MaxHeight
                    : double.NaN);
            Assert.AreEqual(TextTrimming.CharacterEllipsis, text.TextTrimming);

            item.IsPinned = true;
            CompleteLayout(window);
            Assert.IsTrue(pinButton.HasAnimatedProperties);
            Assert.AreEqual(
                1d,
                pinButton.GetAnimationBaseValue(UIElement.OpacityProperty));
            PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(180));
            Assert.AreEqual(1d, pinButton.Opacity, 0.001);
            Assert.IsTrue(pinButton.IsHitTestVisible);
            Assert.AreSame(window.FindResource("AccentBrush"), pinButton.Foreground);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void TextCard_MinPanelWidthFitsOperationGrid()
    {
        // 守卫（1.30.0 随两列网格修订断言，Issue #103；MinPanelWidth 310 产品下限
        // 不变）：最小面板宽度下右半区必须完整容纳两列按钮网格（2×30），备注钮
        // 激活时网格左缘不得侵入左半手势区。
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText(new string('x', 240));
        var store = new LocalStore(AppPaths.ForTests(directory.Root), new AtomicTextWriter());
        var window = CreateWindow(
            board,
            store,
            new WindowSettings(WindowSettings.MinPanelWidth, 640, 80));
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var list = (ListBox)window.FindName("BoardList");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.IsNotNull(container);
            var noteButton = FindDescendants<Button>(container)
                .Single(candidate => candidate.Name == "CardOperationNoteButton");
            FadeAnimation.SetIsActive(noteButton, true);
            CompleteLayout(window);
            var columns = (GridLength)window.FindResource("CardOperationColumnWidth");
            var zone = HalvesZoneOf(container, CardGestureZones.OperationsZone);
            var buttons = FindDescendants<Button>(container)
                .Where(candidate => ReferenceEquals(candidate.Tag, item) &&
                    candidate.Visibility != Visibility.Collapsed)
                .Select(button => new Rect(
                    button.TranslatePoint(new Point(), container),
                    new Size(button.ActualWidth, button.ActualHeight)));
            var strip = buttons.Aggregate((left, right) => Rect.Union(left, right));

            Assert.IsTrue(
                zone.ActualWidth >= 2 * columns.Value,
                $"最小面板宽度 {WindowSettings.MinPanelWidth} 下右半区 {zone.ActualWidth:0.#} 必须容纳两列按钮网格 {2 * columns.Value:0.#}。");
            Assert.IsTrue(
                zone.TranslatePoint(new Point(), container).X <= strip.Left + 0.5,
                $"按钮网格左缘 {strip.Left:0.#} 不得越过右半区左缘 {zone.TranslatePoint(new Point(), container).X:0.#}（不侵入左半手势区）。");
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CardOperationColumns_DoNotMoveWhenPinBecomesVisible()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText("stable actions");
        var window = CreateWindow(directory, board);
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var list = (ListBox)window.FindName("BoardList");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.IsNotNull(container);
            var pin = FindDescendants<Button>(container)
                .Single(candidate => Equals(candidate.CommandParameter, "TogglePin"));
            var selection = FindDescendants<Button>(container)
                .Single(candidate => Equals(candidate.CommandParameter, "ToggleSelection"));
            var contentGrid = (Grid?)pin.Parent;
            Assert.IsNotNull(contentGrid);

            var beforeGridWidth = contentGrid.ActualWidth;
            var beforeSelectionWidth = selection.ActualWidth;
            var beforeSelectionPosition = selection.TranslatePoint(new Point(), contentGrid);

            item.IsPinned = true;
            CompleteLayout(window);

            Assert.AreEqual(beforeGridWidth, contentGrid.ActualWidth, 0.01);
            Assert.AreEqual(beforeSelectionWidth, selection.ActualWidth, 0.01);
            Assert.AreEqual(beforeSelectionPosition.X, selection.TranslatePoint(new Point(), contentGrid).X, 0.01);
            Assert.AreEqual(beforeSelectionPosition.Y, selection.TranslatePoint(new Point(), contentGrid).Y, 0.01);
            Assert.IsTrue(pin.HasAnimatedProperties);
            Assert.AreEqual(
                1d,
                pin.GetAnimationBaseValue(UIElement.OpacityProperty));
            PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(180));
            Assert.AreEqual(1d, pin.Opacity, 0.001);
            Assert.IsTrue(pin.IsHitTestVisible);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ImageCard_UsesThumbnailConverterAtDisplayHeightAnchorWithoutLockingFile()
    {
        using var directory = new TestDirectory();
        var imagePath = Path.Combine(
            TestTempRoot.Root,
            $"悬浮中转站-ui-thumbnail-{Guid.NewGuid():N}.png");
        WritePng(imagePath, width: 1200, height: 600);
        var board = new BoardService();
        var item = board.AddImage(Guid.NewGuid(), "large.png", imagePath);
        var window = CreateWindow(directory, board);
        Image? image = null;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var list = (ListBox)window.FindName("BoardList");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.IsNotNull(container);
            image = FindDescendants<Image>(container).Single();
            // 1.10.1 起缩略图为异步解码:泵调度器直到后台解码结果回到 UI 线程。
            var decodeDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (image.Source is not BitmapSource && DateTime.UtcNow < decodeDeadline)
            {
                PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(50));
            }

            var source = image.Source as BitmapSource;

            Assert.IsNotNull(source);
            var pixelHeight = source.PixelHeight;
            var lockError = TryDeleteFile(imagePath);

            Assert.IsNull(lockError, "The image binding must not retain a source-file handle.");
            // 解码高以显示高 120 DIP × DPI 为锚（1.10.1 时代的 512 宽基线已由
            // 显示高定标取代）：解码尺寸有界且贴合显示需求，不按原尺寸全量解码。
            var scale = VisualTreeHelper.GetDpi(image).PixelsPerDip;
            var expectedHeight = (int)Math.Ceiling(120d * Math.Max(1d, scale));
            Assert.AreEqual(expectedHeight, pixelHeight);
            Assert.AreEqual(120d, image.Height);
            Assert.AreEqual(Stretch.Uniform, image.Stretch);
            Assert.IsFalse(File.Exists(imagePath));
        }
        finally
        {
            if (image is not null)
            {
                BindingOperations.ClearBinding(image, Image.SourceProperty);
                image.Source = null;
            }

            CloseWindow(window);
            _ = TryDeleteFile(imagePath);
        }
    }

    [STATestMethod]
    public void StatusOverlay_SharesTheListRowAndCardsDoNotRouteDelete()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText("delete me");
        var window = CreateWindow(directory, board);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var list = (ListBox)window.FindName("BoardList");
            var overlay = window.FindName("StatusOverlay") as Border;
            Assert.IsNotNull(overlay);
            var panel = (Grid)window.FindName("PanelContentHost");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromItem(item);
            Assert.IsNotNull(container);
            var cardButtons = FindDescendants<Button>(container)
                .Where(candidate => ReferenceEquals(candidate.Tag, item))
                .ToArray();
            var delete = window.FindName("DeleteContentButton") as Button;

            // 三行＝头行(44)/子分组轨行(Auto，Off 塌缩零占位，契约 #57)/列表行(*)；
            // StatusOverlay 与 BoardList 同在列表行（Grid.Row 镜像同值）。
            Assert.AreEqual(3, panel.RowDefinitions.Count);
            Assert.IsTrue(panel.RowDefinitions[1].Height.IsAuto);
            Assert.IsTrue(panel.RowDefinitions[2].Height.IsStar);
            Assert.AreEqual(Grid.GetRow(list), Grid.GetRow(overlay));
            Assert.AreEqual(Visibility.Collapsed, overlay.Visibility);
            Assert.IsFalse(overlay.IsHitTestVisible);
            Assert.IsFalse(cardButtons.Any(candidate =>
                Equals(candidate.CommandParameter, "Delete")));
            Assert.IsNotNull(delete);
            Assert.IsNotNull(GetPrivateMethod("BoardList_ButtonClick"));
            Assert.IsNull(GetPrivateMethod("DeleteButton_Click"));
            Assert.IsNull(GetPrivateMethod("ClearCategoryButton_Click"));
            Assert.AreSame(item, board.Items(BoardCategory.Inbox).Single());
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Close_DuringFailingDeleteWaitsForRollbackBeforePersistingFinalSnapshot()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText("restore before close");
        var store = new FailingFirstSaveBoardStore(directory.Root);
        var operationGate = new BoardOperationGate();
        var clipboard = new ClipboardCaptureService(
            new NeverReadClipboardReader(),
            new ImageNormalizer(store.ImagesDirectory),
            board,
            store,
            _ => { },
            operationGate: operationGate);
        var mutations = new BoardMutationService(board, store, _ => { }, operationGate);
        var window = new MainWindow(
            board,
            store,
            WindowSettings.Default,
            clipboard,
            mutations,
            new DragPayloadService(),
            new ExternalDropPayloadReader(new WindowsDataImageReader()),
            new ExternalDropImportService(
                new ImageNormalizer(store.ImagesDirectory),
                board,
                store,
                _ => { },
                operationGate));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();

        Task<bool>? delete = null;
        window.Dispatcher.BeginInvoke(new Action(() => delete = mutations.DeleteAsync(item.Id)));
        PumpDispatcherUntil(window.Dispatcher, store.FirstSaveStarted.Task);

        var firstCloseReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Dispatcher.BeginInvoke(new Action(() =>
        {
            window.Close(); // The first request is intentionally observed before final shutdown.
            firstCloseReturned.TrySetResult();
        }));
        PumpDispatcherUntil(window.Dispatcher, firstCloseReturned.Task);
        var firstCloseCompletedTheWindow = closed.Task.IsCompleted;

        store.FailFirstSave();
        Assert.IsNotNull(delete);
        PumpDispatcherUntil(window.Dispatcher, Task.WhenAll(delete, closed.Task));

        Assert.IsFalse(firstCloseCompletedTheWindow);
        Assert.IsFalse(delete.GetAwaiter().GetResult());
        CollectionAssert.AreEqual(
            board.CreateSnapshot().Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray(),
            store.LastPersistedSnapshot!.Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray());
    }

    [STATestMethod]
    public void Close_FinalSaveFailureRestoresInputAndAllowsNextMutationAndClose()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var item = board.AddText("move after failed close");
        var store = new FailingFirstSaveBoardStore(
            directory.Root,
            new InvalidOperationException("Injected unexpected final-write failure."));
        var operationGate = new BoardOperationGate();
        var reader = new CountingClipboardReader();
        var clipboard = new ClipboardCaptureService(
            reader,
            new ImageNormalizer(store.ImagesDirectory),
            board,
            store,
            _ => { },
            operationGate: operationGate);
        var mutations = new BoardMutationService(board, store, _ => { }, operationGate);
        var window = new MainWindow(
            board,
            store,
            WindowSettings.Default,
            clipboard,
            mutations,
            new DragPayloadService(),
            new ExternalDropPayloadReader(new WindowsDataImageReader()),
            new ExternalDropImportService(
                new ImageNormalizer(store.ImagesDirectory),
                board,
                store,
                _ => { },
                operationGate));
        var viewModel = (MainWindowViewModel)window.DataContext;
        var closeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName == nameof(MainWindowViewModel.StatusText) &&
                viewModel.StatusText == "退出前保存失败，悬浮中转站暂未关闭。")
            {
                closeFailed.TrySetResult();
            }
        };
        window.Show();

        var closeReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Dispatcher.BeginInvoke(new Action(() =>
        {
            window.Close();
            closeReturned.TrySetResult();
        }));
        PumpDispatcherUntil(window.Dispatcher, closeReturned.Task);
        Assert.IsFalse(window.IsEnabled);
        InvokePrivate(window, "WndProc", nint.Zero, 0x031D, nint.Zero, nint.Zero, false);
        var clipboardReadsDuringClose = reader.ReadCount;

        store.FailFirstSave();
        PumpDispatcherUntil(window.Dispatcher, closeFailed.Task);
        var inputRestored = window.IsEnabled;
        var compactStatus = (Popup)window.FindName("CompactStatusPopup");

        var move = mutations.MoveManyAsync([item.Id], BoardCategory.Prompt, 0);
        PumpDispatcherUntil(window.Dispatcher, move);
        CloseWindow(window);

        Assert.IsTrue(inputRestored);
        Assert.AreEqual(0, clipboardReadsDuringClose);
        Assert.IsTrue(compactStatus.IsOpen);
        Assert.AreEqual(BoardBatchMoveResult.Moved, move.GetAwaiter().GetResult());
        Assert.AreEqual(BoardCategory.Prompt, item.Category);
        Assert.AreEqual("退出前保存失败，悬浮中转站暂未关闭。", viewModel.StatusText);
        CollectionAssert.AreEqual(
            board.CreateSnapshot().Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray(),
            store.LastPersistedSnapshot!.Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray());
    }

    [STATestMethod]
    public void Close_WaitsForClipboardNormalizeAndCleanupBeforeClosed()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var store = new RecordingBoardStore(directory.Root);
        var normalizer = new BlockingImageNormalizer(store.ImagesDirectory);
        var operationGate = new BoardOperationGate();
        var clipboard = new ClipboardCaptureService(
            new SingleClipboardReader(
                new ClipboardSnapshot(
                    91,
                    null,
                    [],
                    null,
                    [ClipboardImageCandidate.FromEncoded("PNG", [0x89, 0x50])])),
            normalizer,
            board,
            store,
            _ => { },
            operationGate: operationGate);
        var window = new MainWindow(
            board,
            store,
            WindowSettings.Default,
            clipboard,
            new BoardMutationService(board, store, _ => { }, operationGate),
            new DragPayloadService(),
            new ExternalDropPayloadReader(new WindowsDataImageReader()),
            new ExternalDropImportService(
                normalizer,
                board,
                store,
                _ => { },
                operationGate));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var normalizeReturnedWhenClosed = false;
        var imageCleanupCompletedWhenClosed = false;
        window.Closed += (_, _) =>
        {
            normalizeReturnedWhenClosed = normalizer.Returned.Task.IsCompleted;
            imageCleanupCompletedWhenClosed = store.ImageDeleted.Task.IsCompleted;
            closed.TrySetResult();
        };
        window.Show();

        InvokePrivate(window, "WndProc", nint.Zero, 0x031D, nint.Zero, nint.Zero, false);
        PumpDispatcherUntil(window.Dispatcher, normalizer.Started.Task);

        window.Close();
        Assert.IsTrue(window.IsVisible);

        normalizer.Release();
        PumpDispatcherUntil(
            window.Dispatcher,
            Task.WhenAll(normalizer.Returned.Task, store.ImageDeleted.Task, closed.Task));

        Assert.IsTrue(normalizeReturnedWhenClosed);
        Assert.IsTrue(imageCleanupCompletedWhenClosed);
        Assert.IsNotNull(normalizer.StoredPath);
        Assert.IsFalse(File.Exists(normalizer.StoredPath));
        Assert.AreEqual(0, board.Items(BoardCategory.Inbox).Count);
        Assert.AreEqual(1, store.SaveCount);
        CollectionAssert.AreEqual(
            board.CreateSnapshot().Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray(),
            store.LastPersistedSnapshot!.Items
                .Select(candidate => (candidate.Id, candidate.Category, candidate.Order))
                .ToArray());
    }

    [STATestMethod]
    public void Close_DrainPendingOperationsHasBoundedTimeoutAndContinues()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.TrackPendingOperation(gate.Task);
            // 测试档短时限（生产默认 10s；R4 上界不变量＝超时后继续而不是无限等）。
            window.PendingDrainTimeout = TimeSpan.FromMilliseconds(200);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            InvokePrivateTask(window, "DrainPendingOperationsAsync");
            stopwatch.Stop();
            Assert.IsTrue(
                stopwatch.Elapsed >= TimeSpan.FromMilliseconds(150),
                "排空必须真的等待在途操作（超时前不提前放弃）。");
            Assert.IsTrue(
                stopwatch.Elapsed < TimeSpan.FromSeconds(3),
                "在途操作永不完时，排空必须在有界时限内放弃并继续（不无限等待）。");
        }
        finally
        {
            window.PendingDrainTimeout = TimeSpan.FromSeconds(10);
            gate.TrySetResult();
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Close_LifecycleLogRecordsShutdownStartAndCompletion()
    {
        // 生命周期日志（批次 2026-11-16 E3）：优雅关闭的起点（谁发起）与终点（冲刷保存落定）
        // 留痕于 <数据根>\logs\lifecycle.log——任何退出路径都留下「谁、何时、为什么」。
        using var directory = new TestDirectory();
        var logPath = LifecycleLog.PathFor(directory.Root);
        var window = CreateWindow(directory, new BoardService(), lifecycleLog: new LifecycleLog(logPath));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler closedHandler = (_, _) => closed.TrySetResult();
        window.Closed += closedHandler;
        try
        {
            window.RequestApplicationExit();
            PumpDispatcherUntil(window.Dispatcher, closed.Task);
        }
        finally
        {
            window.Closed -= closedHandler;
            if (!closed.Task.IsCompleted)
            {
                CloseWindowWithoutSaving(window);
            }
        }

        // 窗口已销毁、日志不再有并发写入，此刻读回是确定性的。
        var text = File.ReadAllText(logPath);
        StringAssert.Contains(text, "|关闭|里程碑|优雅关闭开始 原因=用户请求退出（设置页「退出悬浮中转站」）");
        StringAssert.Contains(text, "|关闭|里程碑|优雅关闭完成 耗时=");
        Assert.IsFalse(text.Contains("|关闭|失败|", StringComparison.Ordinal), "正常关闭不得出现关闭失败记录。");
    }

    [STATestMethod]
    public void Close_FinalSaveFailureReplacesCanceledClipboardTokenAndCapturesNextUpdate()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var store = new FailingFirstSaveBoardStore(directory.Root);
        var operationGate = new BoardOperationGate();
        var reader = new CancelThenTextClipboardReader();
        var clipboard = new ClipboardCaptureService(
            reader,
            new ImageNormalizer(store.ImagesDirectory),
            board,
            store,
            _ => { },
            operationGate: operationGate);
        var window = new MainWindow(
            board,
            store,
            WindowSettings.Default,
            clipboard,
            new BoardMutationService(board, store, _ => { }, operationGate),
            new DragPayloadService(),
            new ExternalDropPayloadReader(new WindowsDataImageReader()),
            new ExternalDropImportService(
                new ImageNormalizer(store.ImagesDirectory),
                board,
                store,
                _ => { },
                operationGate));
        var closeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.IsEnabledChanged += (_, eventArgs) =>
        {
            if (eventArgs.NewValue is true)
            {
                closeFailed.TrySetResult();
            }
        };
        window.Show();

        InvokePrivate(window, "WndProc", nint.Zero, 0x031D, nint.Zero, nint.Zero, false);
        PumpDispatcherUntil(window.Dispatcher, reader.FirstReadStarted.Task);

        window.Close();
        PumpDispatcherUntil(window.Dispatcher, store.FirstSaveStarted.Task);
        var firstReadWasCanceledBeforeFinalSave = reader.FirstReadCanceled.Task.IsCompleted;

        store.FailFirstSave();
        PumpDispatcherUntil(window.Dispatcher, closeFailed.Task);
        InvokePrivate(window, "WndProc", nint.Zero, 0x031D, nint.Zero, nint.Zero, false);
        PumpDispatcherUntil(window.Dispatcher, store.SuccessfulSaveCompleted.Task);

        reader.ReleaseFirstRead();
        PumpDispatcherUntil(window.Dispatcher, reader.FirstReadFinished.Task);
        CloseWindow(window);

        Assert.IsTrue(reader.FirstTokenCanBeCanceled);
        Assert.IsTrue(firstReadWasCanceledBeforeFinalSave);
        Assert.IsTrue(reader.SecondTokenCanBeCanceled);
        Assert.IsFalse(reader.SecondTokenWasCanceled);
        Assert.AreEqual(2, reader.ReadCount);
        Assert.AreEqual("captured after failed close", board.Items(BoardCategory.Inbox).Single().Text);
        Assert.AreEqual(
            "captured after failed close",
            store.LastPersistedSnapshot!.Items.Single().Text);
    }

    [STATestMethod]
    public void CategoryHover_LeavingBeforeIntentTickKeepsWindowCollapsed()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            var timer = GetPrivateField<DispatcherTimer>(window, "_expandIntentTimer");
            var collapseTimer = GetPrivateField<DispatcherTimer>(window, "_collapseTimer");
            EnterCategory(window, BoardCategory.Reference);

            InvokePrivate(window, "Root_MouseLeave", window, NewMouseEventArgs());

            Assert.IsFalse(timer.IsEnabled);
            Assert.IsFalse(collapseTimer.IsEnabled);
            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);
            Assert.AreEqual(WindowSettings.TabWidth, window.Width);
            Assert.IsNull(((MainWindowViewModel)window.DataContext).ActivePanel);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CollapsedCategoryHover_LeavingTabForRailMarginBeforeIntentTickKeepsWindowCollapsed()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var category = viewModel.Categories.Single(
                candidate => candidate.Category == BoardCategory.Reference);
            var tab = FindCategoryTab(window, category);

            tab.RaiseEvent(NewMouseEventArgs(Mouse.MouseEnterEvent, tab));
            tab.RaiseEvent(NewMouseEventArgs(Mouse.MouseLeaveEvent, tab));
            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);

            DpiGeometryAssert.AreEqual(WindowSettings.TabWidth, window.Width, window, PixelQuantization.Single, "意图未提交：窗口保持收起宽。");
            Assert.IsNull(viewModel.ActivePanel);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExpandedCategoryHover_SwitchesImmediatelyWithoutIntentTick()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            ExpandCategory(window, BoardCategory.Reference);

            EnterCategory(window, BoardCategory.Inbox);

            var timer = GetPrivateField<DispatcherTimer>(window, "_expandIntentTimer");
            var viewModel = (MainWindowViewModel)window.DataContext;
            Assert.IsFalse(timer.IsEnabled);
            Assert.AreEqual(BoardCategory.Inbox, viewModel.ActivePanel?.Category);
            Assert.AreEqual(
                WindowSettings.Default.PanelWidth + WindowSettings.TabWidth,
                window.Width);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExpandedRailReveal_KeepsDefaultTabFixedAndAnimatesOnlyOtherTabs()
    {
        using var directory = new TestDirectory();
        var state = new DefaultCaptureCategoryState();
        var window = CreateWindow(directory, new BoardService(), state);
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var collapsedHandle = (ContentControl)window.FindName("CollapsedCategoryHandle");
            var collapsedDefaultTab = FindDescendants<Border>(collapsedHandle).Single(candidate =>
                ReferenceEquals(candidate.DataContext, viewModel.DefaultCapturePanel) &&
                Equals(candidate.Tag, viewModel.DefaultCapturePanel.Category));
            var collapsedDefaultBounds = ScreenBounds(collapsedDefaultTab);

            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var expandedDefaultTab = FindCategoryTab(window, viewModel.DefaultCapturePanel);
            var expandedDefaultBounds = ScreenBounds(expandedDefaultTab);
            DpiGeometryAssert.AreEqualScreen(collapsedDefaultBounds.X, expandedDefaultBounds.X, PixelQuantization.ScreenPair, "展开揭示后默认标签屏幕 X 恒定。");
            DpiGeometryAssert.AreEqualScreen(collapsedDefaultBounds.Y, expandedDefaultBounds.Y, PixelQuantization.ScreenPair, "展开揭示后默认标签屏幕 Y 恒定。");
            DpiGeometryAssert.AreEqual(collapsedDefaultBounds.Width, expandedDefaultBounds.Width, window, PixelQuantization.Pair, "展开揭示后默认标签宽恒定（两次独立测量）。");
            DpiGeometryAssert.AreEqual(collapsedDefaultBounds.Height, expandedDefaultBounds.Height, window, PixelQuantization.Pair, "展开揭示后默认标签高恒定（两次独立测量）。");
            Assert.IsFalse(expandedDefaultTab.HasAnimatedProperties);

            foreach (var category in viewModel.Categories.Where(candidate => !candidate.IsDefaultCapture))
            {
                var tab = FindCategoryTab(window, category);
                var transform = tab.RenderTransform as TranslateTransform;
                Assert.IsNotNull(transform);
                Assert.IsTrue(tab.HasAnimatedProperties);
                Assert.IsTrue(transform.HasAnimatedProperties);
            }

            Assert.AreEqual(
                TimeSpan.FromMilliseconds(120),
                GetPrivateStaticField<TimeSpan>("CategoryRevealAnimationDuration"));
            Assert.AreEqual(6d, GetPrivateStaticField<double>("CategoryRevealOffset"));
            Assert.AreEqual(
                HandoffBehavior.SnapshotAndReplace,
                GetPrivateStaticField<HandoffBehavior>("CategoryRevealAnimationHandoffBehavior"));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void ExpandedRailReveal_IsImmediateWhenSystemAnimationsAreDisabled()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = false;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);

            var viewModel = (MainWindowViewModel)window.DataContext;
            foreach (var category in viewModel.Categories)
            {
                var tab = FindCategoryTab(window, category);
                Assert.IsFalse(tab.HasAnimatedProperties);
                Assert.AreEqual(1d, tab.Opacity);
                if (tab.RenderTransform is TranslateTransform transform)
                {
                    Assert.IsFalse(transform.HasAnimatedProperties);
                    Assert.AreEqual(0d, transform.X);
                }
            }
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void BeginPanelDrag_StopsRunningCategoryRevealAtTerminalValues()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var reference = viewModel.Categories.Single(
                candidate => candidate.Category == BoardCategory.Reference);
            var tab = FindCategoryTab(window, reference);
            var transform = tab.RenderTransform as TranslateTransform;
            Assert.IsNotNull(transform);
            Assert.IsTrue(tab.HasAnimatedProperties);
            Assert.IsTrue(transform.HasAnimatedProperties);

            InvokePrivate(window, "BeginPanelDrag");

            Assert.IsFalse(tab.HasAnimatedProperties);
            Assert.IsFalse(transform.HasAnimatedProperties);
            Assert.AreEqual(1d, tab.Opacity);
            Assert.AreEqual(0d, transform.X);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void RapidCollapsedCategoryHover_CommitsOnlyTheLatestCandidate()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            EnterCategory(window, BoardCategory.Reference);
            EnterCategory(window, BoardCategory.Inbox);

            InvokePrivate(window, "ExpandIntentTimer_Tick", null, EventArgs.Empty);

            var timer = GetPrivateField<DispatcherTimer>(window, "_expandIntentTimer");
            var viewModel = (MainWindowViewModel)window.DataContext;
            Assert.IsFalse(timer.IsEnabled);
            Assert.AreEqual(BoardCategory.Inbox, viewModel.ActivePanel?.Category);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void PanelContentAnimation_IsScopedToNamedChildWithLockedDurations()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            var host = window.FindName("PanelContentHost") as Grid;
            var transform = window.FindName("PanelContentTransform") as TranslateTransform;

            Assert.IsNotNull(host);
            Assert.IsNotNull(transform);
            Assert.AreSame(transform, host.RenderTransform);
            Assert.AreEqual(new Point(0.5, 0.5), host.RenderTransformOrigin);
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(167),
                GetPrivateStaticField<TimeSpan>("ExpandContentAnimationDuration"));
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(140),
                GetPrivateStaticField<TimeSpan>("SwitchContentAnimationDuration"));
            Assert.AreEqual(
                TimeSpan.FromMilliseconds(83),
                GetPrivateStaticField<TimeSpan>("ReducedMotionContentAnimationDuration"));

            ExpandCategory(window, BoardCategory.Reference);

            Assert.IsTrue(host.HasAnimatedProperties);
            Assert.IsFalse(window.HasAnimatedProperties);
            Assert.AreEqual(
                window.Width,
                window.GetAnimationBaseValue(FrameworkElement.WidthProperty));

            EnterCategory(window, BoardCategory.Inbox);

            Assert.IsTrue(host.HasAnimatedProperties);
            Assert.AreEqual(0d, transform.X, 0.01);
            Assert.IsFalse(window.HasAnimatedProperties);
            Assert.AreEqual(
                window.Width,
                window.GetAnimationBaseValue(FrameworkElement.WidthProperty));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void BeginPanelDrag_StopsRunningPanelContentAnimationAtTerminalValues()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            var (host, transform) = FindPanelContent(window);
            StartPanelContentAnimation(host, transform);

            InvokePrivate(window, "BeginPanelDrag");

            AssertPanelContentAnimationStopped(host, transform);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void RootMouseEnter_StopsRunningPanelContentAnimationAtTerminalValues()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());

        try
        {
            window.Show();
            var (host, transform) = FindPanelContent(window);
            StartPanelContentAnimation(host, transform);

            InvokePrivate(window, "Root_MouseEnter", window, NewMouseEventArgs());

            AssertPanelContentAnimationStopped(host, transform);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void PanelContentAnimation_UsesWindowScopedClientAreaAnimationPreference()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            var (host, transform) = FindPanelContent(window);

            InvokePrivate(window, "AnimatePanelContent", false);

            Assert.IsTrue(host.HasAnimatedProperties);
            Assert.IsTrue(transform.HasAnimatedProperties);

            InvokePrivate(window, "StopPanelContentAnimation");
            window.Resources[SystemParameters.ClientAreaAnimationKey] = false;
            CompleteLayout(window);
            InvokePrivate(window, "AnimatePanelContent", false);

            Assert.IsTrue(host.HasAnimatedProperties);
            Assert.IsFalse(transform.HasAnimatedProperties);
            Assert.AreEqual(0d, transform.X);
            Assert.IsTrue(
                GetPrivateStaticField<TimeSpan>("ReducedMotionContentAnimationDuration") <=
                TimeSpan.FromMilliseconds(83));
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void DisablingClientAreaAnimations_StopsRunningPanelContentAnimationAtTerminalValues()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            CompleteLayout(window);
            var (host, transform) = FindPanelContent(window);
            InvokePrivate(window, "AnimatePanelContent", false);
            Assert.IsTrue(window.ClientAreaAnimationsEnabled);
            Assert.IsTrue(host.HasAnimatedProperties);
            Assert.IsTrue(transform.HasAnimatedProperties);

            window.Resources[SystemParameters.ClientAreaAnimationKey] = false;
            CompleteLayout(window);

            Assert.IsFalse(window.ClientAreaAnimationsEnabled);
            AssertPanelContentAnimationStopped(host, transform);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Collapse_KeepsPanelAndItemsSourceAndRestoresTheCategoryOffset()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        AddScrollableItems(board, BoardCategory.Reference);
        var window = CreateWindow(directory, board);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Reference);
            CompleteLayout(window);

            var viewModel = (MainWindowViewModel)window.DataContext;
            var panel = viewModel.ActivePanel;
            var list = (ListBox)window.FindName("BoardList");
            var itemsSource = list.ItemsSource;
            var viewer = FindDescendant<ScrollViewer>(list);

            Assert.IsNotNull(panel);
            Assert.IsNotNull(viewer);
            Assert.AreSame(panel.Items, itemsSource);
            Assert.IsTrue(viewer.ScrollableHeight >= 120, "Test data must make the real list scrollable.");
            ScrollTo(window, viewer, 120);

            var collapseTimer = GetPrivateField<DispatcherTimer>(window, "_collapseTimer");
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), collapseTimer.Interval);

            window.Resources[SystemParameters.ClientAreaAnimationKey] = true;
            InvokePrivate(window, "Root_MouseLeave", window, NewMouseEventArgs());
            Assert.IsTrue(collapseTimer.IsEnabled);
            InvokePrivate(window, "Root_MouseEnter", window, NewMouseEventArgs());
            Assert.IsFalse(collapseTimer.IsEnabled);
            InvokePrivate(window, "Root_MouseLeave", window, NewMouseEventArgs());
            Assert.IsTrue(collapseTimer.IsEnabled);
            InvokePrivate(window, "CollapseTimer_Tick", null, EventArgs.Empty);
            PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(240));
            CompleteLayout(window);

            Assert.AreEqual(WindowSettings.TabWidth, window.Width);
            Assert.AreSame(panel, viewModel.ActivePanel);
            Assert.AreSame(itemsSource, list.ItemsSource);

            ExpandCategory(window, BoardCategory.Reference);
            CompleteLayout(window);

            Assert.AreEqual(120d, viewer.VerticalOffset, 0.5);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void Collapse_HidesExpandedSurfaceBeforeMovingToTheCollapsedRow()
    {
        using var directory = new TestDirectory();
        var window = CreateWindow(directory, new BoardService());
        window.Resources[SystemParameters.ClientAreaAnimationKey] = true;

        try
        {
            window.Show();
            // 本测试隐含「指针在窗外」前提（真实 MouseEnter 会取消进行中的收起）：
            // 先把真实光标移到窗口左侧中性空域，不依赖 runner 光标泊位。
            MoveRealCursorAwayFromWindow(window);
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var viewModel = (MainWindowViewModel)window.DataContext;
            var shell = (Border)window.FindName("WindowShell");
            var expandedWidth = window.Width;
            var expandedHeight = window.Height;
            var expandedTop = window.Top;

            InvokePrivate(window, "Root_MouseLeave", window, NewMouseEventArgs());
            InvokePrivate(window, "CollapseTimer_Tick", null, EventArgs.Empty);

            // 出场动画期间几何保持展开、壳保持可见；动画完成后才进入几何交接。
            DpiGeometryAssert.AreEqual(expandedWidth, window.Width, window, PixelQuantization.Pair, "出场动画期间宽保持展开值（两次独立测量）。");
            DpiGeometryAssert.AreEqual(expandedHeight, window.Height, window, PixelQuantization.Pair, "出场动画期间高保持展开值（两次独立测量）。");
            DpiGeometryAssert.AreEqual(expandedTop, window.Top, window, PixelQuantization.Pair, "出场动画期间顶保持展开值（两次独立测量）。");
            Assert.AreEqual(1d, shell.Opacity);
            Assert.IsTrue(shell.IsHitTestVisible);
            Assert.IsTrue(viewModel.IsPanelExpanded);
            PumpDispatcherFor(window.Dispatcher, TimeSpan.FromMilliseconds(240));
            CompleteLayout(window);

            DpiGeometryAssert.AreEqual(WindowSettings.TabWidth, window.Width, window, PixelQuantization.Single, "收起交接完成后宽＝标签宽。");
            Assert.AreEqual(1d, shell.Opacity);
            Assert.IsTrue(shell.IsHitTestVisible);
            Assert.IsFalse(viewModel.IsPanelExpanded);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void CategorySwitch_RestoresIndependentOffsetsOnTheSingleList()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        AddScrollableItems(board, BoardCategory.Reference);
        AddScrollableItems(board, BoardCategory.Inbox);
        var window = CreateWindow(directory, board);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Reference);
            CompleteLayout(window);

            var list = (ListBox)window.FindName("BoardList");
            var viewer = FindDescendant<ScrollViewer>(list);
            Assert.IsNotNull(viewer);
            Assert.IsTrue(viewer.ScrollableHeight >= 220, "Reference items must be scrollable.");
            ScrollTo(window, viewer, 110);

            EnterCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            Assert.IsTrue(viewer.ScrollableHeight >= 220, "Inbox items must be scrollable.");
            ScrollTo(window, viewer, 210);

            EnterCategory(window, BoardCategory.Reference);
            CompleteLayout(window);
            Assert.AreEqual(110d, viewer.VerticalOffset, 0.5);

            EnterCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            Assert.AreEqual(210d, viewer.VerticalOffset, 0.5);
        }
        finally
        {
            CloseWindow(window);
        }
    }

    [STATestMethod]
    public void PinnedBoundary_AddsGapOnlyBeforeFirstNormalCard()
    {
        using var directory = new TestDirectory();
        var board = new BoardService();
        var normalBottom = board.AddText("normal bottom");
        var normalTop = board.AddText("normal top");
        var pinned = board.AddText("pinned");
        board.SetPinnedMany([pinned.Id], true);
        var window = CreateWindow(directory, board);

        try
        {
            window.Show();
            ExpandCategory(window, BoardCategory.Inbox);
            CompleteLayout(window);
            var list = (ListBox)window.FindName("BoardList");
            var rootStyle = window.FindResource("CardRootStyle");
            Grid Card(BoardItem item) => FindDescendants<Grid>(
                    (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item))
                .Single(candidate => ReferenceEquals(candidate.Style, rootStyle));

            Assert.AreEqual(new Thickness(12, 4, 12, 4), Card(pinned).Margin);
            Assert.AreEqual(new Thickness(12, 10, 12, 4), Card(normalTop).Margin);
            Assert.AreEqual(new Thickness(12, 4, 12, 4), Card(normalBottom).Margin);
        }
        finally
        {
            CloseWindow(window);
        }
    }
}
