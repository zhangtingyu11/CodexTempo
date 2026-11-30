using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexTempo;

public partial class MainWindow : Window
{
    private readonly CodexUsageProvider _reader = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _positionSaveTimer;
    private readonly HashSet<bool> _refreshingSources = new();
    private enum QuotaView { Both, Codex, Gemini }
    private QuotaView _view;
    private UsageSnapshot? _codexSnapshot;
    private UsageSnapshot? _geminiSnapshot;
    private readonly GeminiQuotaWindow _geminiFive = new();
    private readonly GeminiQuotaWindow _geminiWeek = new();
    private const string SourceSettingsKey = @"HKEY_CURRENT_USER\Software\CodexTempo";
    private bool _isDark;
    private bool _isPinned = true;
    private bool _isDocked;
    private bool _allowClose;
    private bool _closePromptOpen;
    private readonly bool _previewMode;
    private DockEdge _dockEdge;
    private readonly Forms.NotifyIcon _trayIcon;
    private PaceTone _currentTone = PaceTone.Waiting;
    private const double FullWidth = 420;
    private const double FullHeight = 340;
    private const double HorizontalCompactWidth = 212;
    private const double HorizontalCompactHeight = 80;
    private const double VerticalCompactWidth = 174;
    private const double VerticalCompactHeight = 88;
    private const double EdgeTouchSlop = 6;
    private const double UndockDistance = 48;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    public MainWindow(bool previewMode = false)
    {
        _previewMode = previewMode;
        InitializeComponent();
        _isDark = ThemeService.Apply(
            Resources,
            Environment.GetCommandLineArgs().Contains("--dark-preview", StringComparer.OrdinalIgnoreCase)
                ? true
                : null);
        _trayIcon = previewMode ? new Forms.NotifyIcon() : CreateTrayIcon();
        if (!previewMode)
            MouseRightButtonUp += (_, e) =>
            {
                _trayIcon.ContextMenuStrip?.Show(Forms.Cursor.Position);
                e.Handled = true;
            };
        if (!previewMode) RestorePosition();
        _positionSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _positionSaveTimer.Tick += (_, _) =>
        {
            _positionSaveTimer.Stop();
            if (!_previewMode && !_isDocked && WindowState == WindowState.Normal)
                WindowPlacementStore.Save(Left, Top);
        };
        LocationChanged += (_, _) =>
        {
            if (_isDocked) return;
            _positionSaveTimer.Stop();
            _positionSaveTimer.Start();
        };
        if (!previewMode) SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _timer.Tick += async (_, _) => await RefreshAsync();
        if (!previewMode)
        {
            Loaded += async (_, _) =>
            {
                Enum.TryParse(ReadPreference("QuotaView"), out _view);
                _codexSnapshot = _reader.StartupSnapshot;
                RenderOverviewRow(false);
                RenderOverviewRow(true);
                ApplyView();
                if (Environment.GetCommandLineArgs().Contains("--start-compact"))
                    DockToNearestEdge();
                else if (Enum.TryParse<DockEdge>(ReadPreference("CompactEdge"), out var edge) && Enum.IsDefined(edge))
                    DockToEdge(edge);
                _timer.Start();
                await RefreshAsync();
            };
        }
        SourceInitialized += (_, _) => ApplyPinnedState();
        Deactivated += (_, _) =>
        {
            if (_isPinned)
                Dispatcher.BeginInvoke(ApplyPinnedState, DispatcherPriority.ApplicationIdle);
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
                Show();
                DockToNearestEdge();
                ApplyPinnedState();
            }
        };
        Closing += OnClosing;
    }

    private static string? ReadPreference(string name)
    {
        try { return Registry.GetValue(SourceSettingsKey, name, null) as string; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return null; }
    }

    private void SavePreference(string name, string value)
    {
        if (_previewMode) return;
        try { Registry.SetValue(SourceSettingsKey, name, value); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { }
    }

    private void SourceButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        foreach (var view in Enum.GetValues<QuotaView>())
        {
            var item = new MenuItem { Header = ViewName(view), IsChecked = view == _view };
            item.Click += (_, _) =>
            {
                _view = view;
                SavePreference("QuotaView", view.ToString());
                ApplyView();
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = SourceButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static string ViewName(QuotaView view) => view == QuotaView.Both ? "总览" : view.ToString();

    private void ApplyView()
    {
        var overview = _isDocked || _view == QuotaView.Both;
        Overview.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        AdvicePanel.Visibility = LimitsPanel.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;
        SourceButton.Content = $"{ViewName(_view)} ▾";
        if (overview)
        {
            SyncLabel.Text = "Codex + Gemini";
            var activeSources = (_codexSnapshot is null ? 0 : 1) + (_geminiSnapshot is null ? 0 : 1);
            StatusDot.Fill = Brush(activeSources switch { 0 => "#8E8E93", 1 => "#FF9F0A", _ => "#34C759" });
            FooterLabel.Text = "每 10 秒刷新";
            return;
        }
        var snapshot = _view == QuotaView.Codex ? _codexSnapshot : _geminiSnapshot;
        if (snapshot is null) { ShowUnavailable(); return; }
        if (_view == QuotaView.Codex) { DisplaySnapshot(snapshot); return; }
        var now = DateTimeOffset.Now;
        AdviceTitle.Text = "Gemini 剩余额度";
        AdviceDetail.Text = "Antigravity · Gemini 模型共享额度";
        AdviceDetail.ToolTip = RatePill.ToolTip = null;
        RateLabel.Text = "Gemini";
        ApplyTone(PaceTone.Calm);
        UpdateLimit(snapshot.FiveHour, FivePercent, FiveProgress, FiveReset, now, gemini: true);
        UpdateLimit(snapshot.Week, WeekPercent, WeekProgress, WeekReset, now, gemini: true);
        StatusDot.Fill = Brush("#34C759");
        SyncLabel.Text = $"额度查询 · {snapshot.CapturedAt:HH:mm:ss}";
    }

    private Task RefreshAsync() => Task.WhenAll(RefreshSourceAsync(false), RefreshSourceAsync(true));

    private async Task RefreshSourceAsync(bool gemini)
    {
        if (!_refreshingSources.Add(gemini)) return;
        UsageSnapshot? latest;
        try
        {
            latest = gemini ? await Task.Run(AntigravityUsageReader.ReadLatestAsync) : await _reader.ReadLatestAsync();
        }
        catch { latest = null; }
        finally { _refreshingSources.Remove(gemini); }
        if (gemini)
        {
            var now = DateTimeOffset.Now;
            var five = _geminiFive.Observe(latest?.FiveHour, now);
            var week = _geminiWeek.Observe(latest?.Week, now);
            _geminiSnapshot = latest is null ? null : latest with { FiveHour = five, Week = week };
        }
        else _codexSnapshot = latest;
        RenderOverviewRow(gemini);
        ApplyView();
    }

    private sealed record QuotaValue(string Percent, string Reset, string Detail);

    private void RenderOverviewRow(bool gemini)
    {
        var snapshot = gemini ? _geminiSnapshot : _codexSnapshot;
        var source = gemini ? "Gemini" : "Codex";
        var now = DateTimeOffset.Now;
        QuotaValue Cell(LimitWindow? limit)
        {
            if (limit is null)
                return new("—", "暂无额度", gemini ? "等待 Antigravity 的额度数据" : "等待 Codex 的额度数据");
            var percent = gemini ? GeminiQuotaWindow.PercentText(limit) : $"{limit.RemainingPercent:0}%";
            var reset = $"{RecommendationEngine.FormatDuration(limit.TimeRemaining(now))}后重置";
            if (limit.IncreasePending) return new(percent, "回升待确认", $"上次确认剩余 {percent} · {reset}，正在确认新额度");
            return new(percent, reset, $"{source} 剩余 {percent} · {reset}\n快照时间 {snapshot!.CapturedAt.ToLocalTime():MM-dd HH:mm:ss}");
        }
        (gemini ? GeminiFive : CodexFive).Content = Cell(snapshot?.FiveHour);
        (gemini ? GeminiWeek : CodexWeek).Content = Cell(snapshot?.Week);
    }

    private void DisplaySnapshot(UsageSnapshot snapshot)
    {
            var now = DateTimeOffset.Now;
            var advice = RecommendationEngine.Recommend(snapshot, now);
            AdviceTitle.Text = advice.Title;
            AdviceDetail.Text = advice.Detail;
            AdviceDetail.ToolTip = "今日已用量根据昨天最后一条额度快照与当前快照的差值估算；不是官方逐日账单。";
            RateLabel.Text = advice.RateLabel;
            RatePill.ToolTip = BuildPaceTooltip(advice);
            ApplyTone(advice.Tone);
            UpdateLimit(snapshot.FiveHour, FivePercent, FiveProgress, FiveReset, now);
            UpdateLimit(snapshot.Week, WeekPercent, WeekProgress, WeekReset, now);

            var age = now - snapshot.CapturedAt;
            var isLive = snapshot.SourceFile == CodexAppServerClient.SourceName;
            var isCachedLive = snapshot.SourceFile == CodexUsageProvider.CachedSourceName;
            var fresh = isLive || age < TimeSpan.FromMinutes(3);
            StatusDot.Fill = Brush(isCachedLive ? "#FF9F0A" : fresh ? "#34C759" : "#FF9F0A");
            SyncLabel.Text = isLive
                ? $"实时查询 · {snapshot.CapturedAt.ToLocalTime():HH:mm:ss}"
                : isCachedLive
                ? $"上次记录 · {snapshot.CapturedAt.ToLocalTime():MM-dd HH:mm}"
                : fresh
                ? $"额度更新 · {snapshot.CapturedAt.ToLocalTime():HH:mm:ss}"
                : $"最后额度 · {snapshot.CapturedAt.ToLocalTime():MM-dd HH:mm}";
            FooterLabel.Text = "每 10 秒查询实时额度";
    }

    private static void UpdateLimit(
        LimitWindow? limit,
        TextBlock percent,
        System.Windows.Controls.ProgressBar progress,
        TextBlock reset,
        DateTimeOffset now, bool gemini = false)
    {
        if (limit is null)
        {
            percent.Text = "--%";
            progress.Value = 0;
            reset.Text = "暂无快照";
            return;
        }
        percent.Text = gemini ? GeminiQuotaWindow.PercentText(limit) : $"{limit.RemainingPercent:0}%";
        progress.Value = limit.RemainingPercent;
        reset.Text = limit.IncreasePending ? "回升待确认" : $"{RecommendationEngine.FormatDuration(limit.TimeRemaining(now))} 后重置";
    }

    private void ApplyTone(PaceTone tone)
    {
        _currentTone = tone;
        var (pill, text) = (_isDark, tone) switch
        {
            (true, PaceTone.Encourage) => ("#20382A", "#66D487"),
            (true, PaceTone.Caution) => ("#3B3120", "#FFB340"),
            (true, PaceTone.Urgent) => ("#3D2524", "#FF6961"),
            (true, PaceTone.Waiting) => ("#343438", "#A3A3AA"),
            (true, _) => ("#20334A", "#64A8FF"),
            (false, PaceTone.Encourage) => ("#E8F7ED", "#248A3D"),
            (false, PaceTone.Caution) => ("#FFF4DF", "#9A6700"),
            (false, PaceTone.Urgent) => ("#FFF0ED", "#C9342B"),
            (false, PaceTone.Waiting) => ("#EBEBF0", "#6E6E73"),
            _ => ("#E7F1FF", "#0066CC")
        };
        RatePill.Background = Brush(pill);
        RateLabel.Foreground = Brush(text);
        FiveProgress.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
        WeekProgress.Foreground = (System.Windows.Media.Brush)FindResource("Accent");
    }

    private void ShowUnavailable()
    {
        AdviceTitle.Text = "暂时无法获取额度";
        AdviceDetail.Text = _view == QuotaView.Gemini ? "请打开 Antigravity 并登录，将自动重试" : "请确认已登录 Codex 且网络可用，将自动重试";
        AdviceDetail.ToolTip = null;
        RatePill.ToolTip = null;
        if (_view == QuotaView.Gemini) AdviceTitle.Text = "等待 Gemini 额度";
        RateLabel.Text = "本地待命";
        ApplyTone(PaceTone.Waiting);
        SyncLabel.Text = "等待额度 · 每 10 秒重试";
        UpdateLimit(null, FivePercent, FiveProgress, FiveReset, DateTimeOffset.Now);
        UpdateLimit(null, WeekPercent, WeekProgress, WeekReset, DateTimeOffset.Now);
        StatusDot.Fill = Brush(_isDark ? "#77777E" : "#8E8E93");
    }

    public void PreparePreview()
    {
        var now = DateTimeOffset.Now;
        var sample = new UsageSnapshot(
            new LimitWindow(36, 300, now.AddHours(3.4)),
            new LimitWindow(42, 10080, now.AddDays(3.8)),
            now,
            "preview.jsonl");
        _codexSnapshot = sample;
        _geminiSnapshot = sample with { FiveHour = new(4, 300, now.AddHours(1)), Week = new(1, 10080, now.AddDays(6)) };
        RenderOverviewRow(false);
        RenderOverviewRow(true);
        ApplyView();
    }

    public void PrepareCompactPreview() => DockToEdge(DockEdge.Right);

    public void PrepareHorizontalCompactPreview() => DockToEdge(DockEdge.Bottom);

    private static SolidColorBrush Brush(string color) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));

    private static string BuildPaceTooltip(PaceAdvice advice)
    {
        var delta = (advice.RateMultiplier - 1) * 100;
        var action = delta switch
        {
            > 4 => $"比均匀速度多用约 {delta:0}%",
            < -4 => $"比均匀速度少用约 {Math.Abs(delta):0}%",
            _ => "保持均匀速度"
        };
        return $"1.0× 表示刚好在周额度重置前用完。\n当前建议：{action}。";
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            FindAncestor<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject) is not null)
            return;

        if (_isDocked && e.ClickCount >= 2)
        {
            ExpandFromDock();
            e.Handled = true;
            return;
        }

        DragMove();
        EvaluateEdgeDock();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        ApplyPinnedState();
    }

    private void ApplyPinnedState()
    {
        Topmost = _isPinned;
        PinButton.Content = _isPinned ? "\uE840" : "\uE77A";
        PinButton.Foreground = _isPinned
            ? (System.Windows.Media.Brush)FindResource("Accent")
            : (System.Windows.Media.Brush)FindResource("Muted");
        PinButton.ToolTip = _isPinned ? "已置顶，点击取消" : "未置顶，点击保持在最前";

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            SetWindowPos(
                handle,
                _isPinned ? HwndTopmost : HwndNotTopmost,
                0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        var startup = new Forms.ToolStripMenuItem("开机启动");
        menu.Opening += (_, _) =>
        {
            try { startup.Checked = StartupSettings.Enabled; startup.Enabled = true; }
            catch { startup.Enabled = false; }
        };
        startup.Click += (_, _) =>
        {
            try { StartupSettings.SetEnabled(!StartupSettings.Enabled); startup.Checked = StartupSettings.Enabled; }
            catch (Exception ex) { System.Windows.MessageBox.Show("无法更改开机启动设置：" + ex.Message, "Codex Tempo"); }
        };
        menu.Items.Add(startup);
        menu.Items.Add("立即刷新", null, async (_, _) => await RefreshAsync());
        menu.Items.Add("显示完整面板", null, (_, _) => ShowFromTray());
        menu.Items.Add("切换置顶", null, (_, _) =>
        {
            _isPinned = !_isPinned;
            ApplyPinnedState();
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) =>
        {
            RequestExit();
        });

        var icon = new Forms.NotifyIcon
        {
            Text = "Codex Tempo",
            Icon = CreateTrayLeafIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => ShowFromTray();
        return icon;
    }

    private static Drawing.Icon CreateTrayLeafIcon()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                using var associated = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (associated is not null) return (Drawing.Icon)associated.Clone();
            }
        }
        catch
        {
        }

        using var bitmap = new Drawing.Bitmap(32, 32, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(Drawing.Color.Transparent);
            using var background = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 0, 122, 255));
            using var leaf = new Drawing.SolidBrush(Drawing.Color.White);
            using var vein = new Drawing.Pen(Drawing.Color.FromArgb(255, 0, 98, 214), 2.2f)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round
            };
            graphics.FillEllipse(background, 1, 1, 30, 30);
            graphics.FillEllipse(leaf, 8, 5, 16, 22);
            graphics.DrawLine(vein, 9, 23, 23, 8);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Drawing.Icon.FromHandle(handle);
            return (Drawing.Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void ShowFromTray()
    {
        if (_isDocked)
            ExpandFromDock();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        ApplyPinnedState();
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => DockToNearestEdge();

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_isDocked && FindAncestor<System.Windows.Controls.Button>(
                e.OriginalSource as DependencyObject) is null)
        {
            ExpandFromDock();
            e.Handled = true;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => PromptForCloseChoice();

    private void PromptForCloseChoice()
    {
        if (_closePromptOpen) return;

        _closePromptOpen = true;
        try
        {
            var dialog = new CloseChoiceDialog
            {
                Owner = this,
                Topmost = _isPinned
            };
            dialog.ShowDialog();

            switch (dialog.Choice)
            {
                case CloseChoice.HideToTray:
                    HideToTray();
                    break;
                case CloseChoice.Exit:
                    RequestExit();
                    break;
            }
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void HideToTray()
    {
        Hide();
    }

    private void RequestExit()
    {
        _allowClose = true;
        Close();
    }

    private void RestorePosition()
    {
        if (WindowPlacementStore.Load() is { } saved && IsVisiblePosition(saved.Left, saved.Top))
        {
            Left = saved.Left;
            Top = saved.Top;
            return;
        }

        var area = SystemParameters.WorkArea;
        var instanceOffset = Math.Clamp(
            Process.GetProcessesByName("CodexTempo").Length - 1,
            0,
            5) * 28;
        Left = Math.Max(area.Left, area.Right - Width - 24 - instanceOffset);
        Top = Math.Max(area.Top, area.Bottom - Height - 24 - instanceOffset);
    }

    private static bool IsVisiblePosition(double left, double top)
    {
        const double visibleEdge = 48;
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        return left + visibleEdge >= virtualLeft && left <= virtualRight - visibleEdge &&
               top + visibleEdge >= virtualTop && top <= virtualBottom - visibleEdge;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _isDark = ThemeService.Apply(Resources);
            ApplyTone(_currentTone);
            ApplyPinnedState();
        });
    }

    private void EvaluateEdgeDock()
    {
        var geometry = GetWindowGeometry();
        if (geometry is null) return;

        var (_, rect, work, dpi) = geometry.Value;
        var horizontalSlop = (int)Math.Ceiling(EdgeTouchSlop * dpi.DpiScaleX);
        var verticalSlop = (int)Math.Ceiling(EdgeTouchSlop * dpi.DpiScaleY);
        var touched = FindTouchedEdge(rect, work, horizontalSlop, verticalSlop);

        if (touched is not null)
        {
            DockToEdge(touched.Value);
            return;
        }

        var undockX = (int)Math.Ceiling(UndockDistance * dpi.DpiScaleX);
        var undockY = (int)Math.Ceiling(UndockDistance * dpi.DpiScaleY);
        if (_isDocked &&
            rect.Left - work.Left > undockX &&
            work.Right - rect.Right > undockX &&
            rect.Top - work.Top > undockY &&
            work.Bottom - rect.Bottom > undockY)
            ExpandFromDock();
    }

    private static DockEdge? FindTouchedEdge(
        NativeRect rect,
        NativeRect work,
        int horizontalSlop,
        int verticalSlop)
    {
        var matches = new[]
        {
            (Edge: DockEdge.Left, Gap: rect.Left - work.Left, Slop: horizontalSlop),
            (Edge: DockEdge.Right, Gap: work.Right - rect.Right, Slop: horizontalSlop),
            (Edge: DockEdge.Top, Gap: rect.Top - work.Top, Slop: verticalSlop),
            (Edge: DockEdge.Bottom, Gap: work.Bottom - rect.Bottom, Slop: verticalSlop)
        }
        .Where(item => item.Gap <= item.Slop)
        .OrderBy(item => item.Gap)
        .ToArray();

        return matches.Length == 0 ? null : matches[0].Edge;
    }

    public static bool RunDockingSelfTest()
    {
        var primary = new NativeRect { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        var secondary = new NativeRect { Left = -1920, Top = 167, Right = 0, Bottom = 1199 };
        return FindTouchedEdge(
                   new NativeRect { Left = 0, Top = 220, Right = 372, Bottom = 498 },
                   primary, 6, 6) == DockEdge.Left
               && FindTouchedEdge(
                   new NativeRect { Left = 1800, Top = 220, Right = 2010, Bottom = 498 },
                   primary, 6, 6) == DockEdge.Right
               && FindTouchedEdge(
                   new NativeRect { Left = 500, Top = 800, Right = 872, Bottom = 1040 },
                   primary, 6, 6) == DockEdge.Bottom
               && FindTouchedEdge(
                   new NativeRect { Left = -1922, Top = 300, Right = -1550, Bottom = 578 },
                   secondary, 6, 6) == DockEdge.Left
               && FindTouchedEdge(
                   new NativeRect { Left = 100, Top = 100, Right = 472, Bottom = 378 },
                   primary, 6, 6) is null;
    }

    private void DockToNearestEdge()
    {
        var geometry = GetWindowGeometry();
        if (geometry is null) return;

        var (_, rect, work, _) = geometry.Value;
        var centerX = (rect.Left + rect.Right) / 2;
        var centerY = (rect.Top + rect.Bottom) / 2;
        var nearest = new[]
        {
            (Edge: DockEdge.Left, Distance: Math.Abs(centerX - work.Left)),
            (Edge: DockEdge.Right, Distance: Math.Abs(work.Right - centerX)),
            (Edge: DockEdge.Top, Distance: Math.Abs(centerY - work.Top)),
            (Edge: DockEdge.Bottom, Distance: Math.Abs(work.Bottom - centerY))
        }.MinBy(item => item.Distance);
        DockToEdge(nearest.Edge);
    }

    private void DockToEdge(DockEdge edge)
    {
        _isDocked = true;
        _dockEdge = edge;
        SavePreference("CompactEdge", edge.ToString());
        var isVertical = edge is DockEdge.Left or DockEdge.Right;
        HeaderRow.Height = new GridLength(0);
        AdviceRow.Height = new GridLength(0);
        LimitsRow.Height = new GridLength(1, GridUnitType.Star);
        FooterRow.Height = new GridLength(0);
        Overview.Tag = "Compact";
        Overview.Margin = new Thickness(0);
        Overview.Padding = new Thickness(10, 3, 10, 3);
        ApplyView();
        Width = isVertical ? VerticalCompactWidth : HorizontalCompactWidth;
        Height = isVertical ? VerticalCompactHeight : HorizontalCompactHeight;
        WidgetShell.Effect = null;
        WidgetShell.Margin = new Thickness(0);
        WidgetShell.CornerRadius = new CornerRadius(12);
        WidgetShell.ToolTip = "拖离屏幕边缘或双击，恢复完整面板";

        UpdateLayout();
        var geometry = GetWindowGeometry();
        if (geometry is null) return;

        var (handle, rect, work, dpi) = geometry.Value;
        var width = (int)Math.Ceiling(Width * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(Height * dpi.DpiScaleY);
        var x = edge switch
        {
            DockEdge.Left => work.Left,
            DockEdge.Right => work.Right - width,
            _ => Math.Clamp(rect.Left, work.Left, work.Right - width)
        };
        var y = edge switch
        {
            DockEdge.Top => work.Top,
            DockEdge.Bottom => work.Bottom - height,
            _ => Math.Clamp(rect.Top, work.Top, work.Bottom - height)
        };
        SetWindowPos(
            handle,
            _isPinned ? HwndTopmost : HwndNotTopmost,
            x, y, width, height,
            SwpNoActivate);
    }

    private void ExpandFromDock()
    {
        if (!_isDocked) return;

        var previousEdge = _dockEdge;
        _isDocked = false;
        SavePreference("CompactEdge", "");
        HeaderRow.Height = new GridLength(54);
        AdviceRow.Height = new GridLength(76);
        LimitsRow.Height = new GridLength(142);
        FooterRow.Height = new GridLength(1, GridUnitType.Star);
        Width = FullWidth;
        Height = FullHeight;
        WidgetShell.Effect =
            (System.Windows.Media.Effects.Effect)FindResource("SoftShadow");
        WidgetShell.Margin = new Thickness(12);
        WidgetShell.CornerRadius = new CornerRadius(18);
        Overview.Tag = null;
        Overview.Margin = new Thickness(20, 8, 20, 0);
        Overview.Padding = new Thickness(12, 9, 12, 9);
        ApplyView();
        WidgetShell.ToolTip = null;

        UpdateLayout();
        var geometry = GetWindowGeometry();
        if (geometry is null) return;

        var (handle, rect, work, dpi) = geometry.Value;
        var width = (int)Math.Ceiling(Width * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(Height * dpi.DpiScaleY);
        var insetX = (int)Math.Ceiling(12 * dpi.DpiScaleX);
        var insetY = (int)Math.Ceiling(12 * dpi.DpiScaleY);
        var x = previousEdge switch
        {
            DockEdge.Left => work.Left + insetX,
            DockEdge.Right => work.Right - width - insetX,
            _ => Math.Clamp(rect.Left, work.Left, work.Right - width)
        };
        var y = previousEdge switch
        {
            DockEdge.Top => work.Top + insetY,
            DockEdge.Bottom => work.Bottom - height - insetY,
            _ => Math.Clamp(rect.Top, work.Top, work.Bottom - height)
        };
        SetWindowPos(
            handle,
            _isPinned ? HwndTopmost : HwndNotTopmost,
            x, y, width, height,
            SwpNoActivate);
    }

    private (IntPtr Handle, NativeRect Rect, NativeRect Work, DpiScale Dpi)? GetWindowGeometry()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect))
            return null;

        const uint monitorDefaultToNearest = 2;
        var monitor = MonitorFromWindow(handle, monitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return null;

        return (handle, rect, info.WorkArea, VisualTreeHelper.GetDpi(this));
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke((Action)PromptForCloseChoice);
            return;
        }

        _timer.Stop();
        _positionSaveTimer.Stop();
        if (!_previewMode && !_isDocked) WindowPlacementStore.Save(Left, Top);
        if (!_previewMode) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _reader.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }

    private enum DockEdge
    {
        Left,
        Right,
        Top,
        Bottom
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
