using System.Data;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Hardcodet.Wpf.TaskbarNotification;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Media.Control;
using DynamicIsland.Models;
using DynamicIsland.Services;
using DynamicIsland.Views;
using Serilog;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    enum IslandState { Idle, Compact, Expanded }

    private sealed class DockEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Target { get; init; }
        public string Kind { get; init; } = "Path";
        public bool IsPinned { get; set; }
        public bool IsFavorite { get; set; }
        public IntPtr WindowHandle { get; set; }
        public string? WindowTitle { get; set; }
        public LaunchpadAppEntry? CatalogEntry { get; set; }
    }

    // ---------- Win32 ----------
    const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const uint MOD_NOREPEAT = 0x4000;
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("gdi32.dll", SetLastError = true)] static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("user32.dll", SetLastError = true)] static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("gdi32.dll", SetLastError = true)] static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    static readonly IntPtr HwndTopmost = new(-1);
    const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040;
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(IntPtr h);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus s);
    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus { public byte AC, Flag, Percent, Sys; public int Life, Full; }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint fileAttributes, out DockShellFileInfo info, uint fileInfoSize, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr iconHandle);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Mon, Work; public uint Flags; }
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly List<string> _shelf = new();

    GlobalSystemMediaTransportControlsSessionManager? _mgr;
    Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs>? _managerSessionChanged;
    Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs>? _managerSessionsChanged;
    HwndSource? _hwndSource;
    WindowsKeyTapHook? _windowsKeyHook;
    LaunchpadWindow? _launchpadWindow;
    IntPtr _hwnd;
    bool _clipboardListenerEnabled;
    bool _isClosing;
    readonly SettingsStore _settingsStore;
    readonly WindowsSearchService _windowsSearchService;
    readonly InstalledAppCatalogService _installedAppCatalogService;
    readonly Dictionary<string, ImageSource?> _dockIconCache = new(StringComparer.OrdinalIgnoreCase);
    bool _appCatalogLoaded;
    private Task _catalogRefreshTask = Task.CompletedTask;
    GlobalSystemMediaTransportControlsSession? _session;
    readonly List<GlobalSystemMediaTransportControlsSession> _mediaSessions = new();
    bool _updatingMediaSessionCombo;
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromMilliseconds(700) };
    readonly DispatcherTimer _mediaRefreshDebounce = new() { Interval = TimeSpan.FromMilliseconds(140) };
    bool _isMediaSeeking;
    bool _islandRegionUpdatePending;
    readonly List<string> _clips = new();
    readonly List<(string Name, string Path)> _searchApps = new();
    readonly List<(string Name, string Path)> _currentSearchMatches = new();
    bool _searchIndexLoaded;
    bool _hover, _pinned, _searchOpen, _playing, _pomoRunning, _pomoHasStarted, _pomoCompleted;
    readonly Stopwatch _stopwatch = new();
    string _title = "", _osdText = "";
    DateTime _osdUntil = DateTime.MinValue;
    TimeSpan _pomoLeft;
    DateTime _pomoEnd;
    int _tab, _secs;
    string _launchpadSignature = "";
    IslandState _state = IslandState.Idle;
    private RadialGradientBrush? _islandPointerGlowBrush;
    private int _dockRefreshRunning;
    private int _dockRefreshPending;
    private Window? _expandedDashboardWindow;
    private Border? _expandedDashboardGlassCard;
    private IntPtr _expandedDashboardHwnd;
    private bool _dashboardRegionUpdatePending;

    public MainWindow(SettingsStore settingsStore, WindowsSearchService windowsSearchService, InstalledAppCatalogService installedAppCatalogService)
    {
        _settingsStore = settingsStore;
        _windowsSearchService = windowsSearchService;
        _installedAppCatalogService = installedAppCatalogService;
        _set = _settingsStore.Load();
        // A saved catalog is immediately usable; the live Windows scan refreshes it in the background.
        _appCatalogLoaded = _set.LaunchpadApps.Count > 0;
        _pomoLeft = TimeSpan.FromMinutes(_set.PomoMinutes);
        InitializeComponent();
        CreateExpandedDashboardHost();
        if (FindResource("IslandPointerGlowBrush") is RadialGradientBrush pointerGlow)
        {
            _islandPointerGlowBrush = pointerGlow.IsFrozen ? pointerGlow.Clone() : pointerGlow;
            IslandPointerGlow.Background = _islandPointerGlowBrush;
        }
        ApplyGlassTint();
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = _set.TopOffset;
        _tick.Tick += (_, _) => OnTick();
        _mediaRefreshDebounce.Tick += async (_, _) =>
        {
            _mediaRefreshDebounce.Stop();
            await UpdateMediaAsync();
        };
        using (var rk = Registry.CurrentUser.OpenSubKey(RunKey)) StartupItem.IsChecked = rk?.GetValue("DynamicIsland") != null;
        PomoBtn.Content = PomoLabel(); CreateTray(); InitFeatures();
        SizeChanged += (_, _) => ScheduleIslandRegionUpdate();
        Island.SizeChanged += (_, e) =>
        {
            double r = Math.Min(e.NewSize.Height / 2, 28);
            Island.CornerRadius = new CornerRadius(r);
            Island.Clip = new RectangleGeometry(new System.Windows.Rect(0, 0, e.NewSize.Width, e.NewSize.Height), r, r);

            // The HWND itself follows the pill's animated dimensions. DWM Acrylic is
            // applied to the HWND bounds, so keeping the HWND tight prevents a large
            // translucent rectangle from appearing underneath the actual island.
            if (WindowState == WindowState.Normal && IsLoaded)
            {
                Left = (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2;
                Top = _set.TopOffset;
            }
            ScheduleIslandRegionUpdate();
            PositionExpandedDashboard();
        };
        SizeChanged += (_, _) => PositionExpandedDashboard();
        _collapse.Tick += (_, _) => { _collapse.Stop(); Refresh(); };
        Deactivated += (_, _) => { if (_searchOpen) CloseSearch(); };
        _tick.Start();
        Loaded += async (_, _) =>
        {
            // Create the Launchpad HWND and XAML tree immediately, invisible. Its app
            // catalog and icons are then populated during startup so the Windows-key
            // opening does not pay the window-construction cost.
            try
            {
                var launchpad = EnsureLaunchpadWindow();
                launchpad.Prewarm();
                if (_set.LaunchpadApps.Count > 0)
                {
                    launchpad.PreloadIcons(_set.LaunchpadApps.Where(app => !app.IsHidden)
                        .OrderBy(app => app.SortOrder).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase));
                    await Dispatcher.InvokeAsync(launchpad.PrepareFirstPage, DispatcherPriority.ApplicationIdle);
                }
                else launchpad.ShowCatalogLoading();
            }
            catch (Exception ex) { Log.Warning(ex, "Launchpad prewarm failed; it will be created on demand"); }
            // Start discovery while media APIs initialize. The cached app list is used
            // immediately; the registry/AppsFolder refresh never blocks Launchpad opening.
            _ = RefreshInstalledAppCatalogAsync();
            try { await InitMediaAsync(); } catch (Exception ex) { Log.Warning(ex, "Media session initialization failed"); }
            _ = LoadSearchIndexAsync();
            ApplyModeTab();
            RefreshHomeDock();
            Refresh();
            ScheduleIslandRegionUpdate();
        };
    }

    private void CreateExpandedDashboardHost()
    {
        if (_expandedDashboardWindow != null) return;
        if (ExpandedPanel.Parent is not Panel parent)
            throw new InvalidOperationException("The expanded dashboard panel is not attached to a WPF Panel.");

        // Keep the Dynamic Island HWND capsule-sized at all times. The expanded workspace
        // lives in its own rounded acrylic window underneath it, so DWM never paints a
        // large backdrop rectangle behind the small pill.
        parent.Children.Remove(ExpandedPanel);
        ExpandedPanel.Margin = new Thickness(0);
        ExpandedPanel.HorizontalAlignment = HorizontalAlignment.Center;
        ExpandedPanel.VerticalAlignment = VerticalAlignment.Center;
        ExpandedPanel.Opacity = 0;
        ExpandedPanel.IsHitTestVisible = false;

        var rim = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0xA0, 255, 255, 255), 0));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x36, 255, 255, 255), 0.18));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, 255, 255, 255), 0.72));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x65, 255, 255, 255), 1));

        _expandedDashboardGlassCard = new Border
        {
            Width = 680,
            Height = 504,
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(28),
            Background = Brushes.Transparent,
            BorderBrush = rim,
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            ClipToBounds = true,
            Child = ExpandedPanel
        };

        var dashboard = new Window
        {
            Title = "Dynamic Island Workspace",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = false,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = true,
            Topmost = true,
            Width = 680,
            Height = 504,
            Opacity = 0,
            WindowStartupLocation = WindowStartupLocation.Manual,
            // Owner is assigned immediately before the dashboard is first shown.
            // Setting it here is too early: MainWindow is still inside its constructor
            // and WPF requires an owner window to have been shown at least once.
            Content = _expandedDashboardGlassCard
        };
        dashboard.SourceInitialized += (_, _) =>
        {
            _expandedDashboardHwnd = new WindowInteropHelper(dashboard).Handle;
            bool applied = GlassMaterialService.ApplyDesktopAcrylic(_expandedDashboardHwnd, out int result, out bool fallback);
            Log.Information("Expanded workspace glass initialized. Applied={Applied}, CompatibilityFallback={Fallback}, HRESULT=0x{Result:X8}", applied, fallback, result);
            ApplyExpandedDashboardRegion();
            EnsureExpandedDashboardTopmost();
        };
        dashboard.SizeChanged += (_, _) => ScheduleExpandedDashboardRegionUpdate();
        dashboard.Activated += (_, _) => EnsureExpandedDashboardTopmost();
        dashboard.Closing += (_, args) =>
        {
            if (!_isClosing)
            {
                args.Cancel = true;
                HideExpandedDashboard(immediate: false);
            }
        };
        _expandedDashboardWindow = dashboard;
        ApplyExpandedDashboardTint();
    }

    private void ApplyExpandedDashboardTint()
    {
        if (_expandedDashboardGlassCard == null) return;
        // Keep the acrylic visible; the app surface adds only a barely perceptible
        // neutral tint. An opaque black fallback is intentionally never used.
        // Do not paint a dark rectangle under the pill. DWM owns the live backdrop;
        // the dashboard card remains transparent, with only the XAML content surfaces
        // providing subtle local contrast.
        int alpha = Math.Clamp((int)Math.Round(_set.GlassTint * 0.06), 0, 6);
        _expandedDashboardGlassCard.Background = alpha == 0
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb((byte)alpha, 9, 12, 18));
    }

    private void PositionExpandedDashboard()
    {
        var dashboard = _expandedDashboardWindow;
        if (dashboard == null) return;
        double width = dashboard.Width;
        double height = dashboard.Height;
        double centerX = Left + Math.Max(ActualWidth, Width) / 2.0;
        double desiredLeft = centerX - width / 2.0;
        double desiredTop = Top + 38 + 12;
        double workRight = SystemParameters.WorkArea.Right;
        double workBottom = SystemParameters.WorkArea.Bottom;
        double workLeft = SystemParameters.WorkArea.Left;
        double workTop = SystemParameters.WorkArea.Top;
        dashboard.Left = Math.Clamp(desiredLeft, workLeft + 12, Math.Max(workLeft + 12, workRight - width - 12));
        dashboard.Top = Math.Clamp(desiredTop, workTop + 8, Math.Max(workTop + 8, workBottom - height - 12));
    }

    private void EnsureExpandedDashboardTopmost()
    {
        if (_expandedDashboardHwnd == IntPtr.Zero) return;
        _ = SetWindowPos(_expandedDashboardHwnd, HwndTopmost, 0, 0, 0, 0,
            SwpNoSize | SwpNoMove | SwpShowWindow | SwpNoActivate);
    }

    private void ScheduleExpandedDashboardRegionUpdate()
    {
        if (_dashboardRegionUpdatePending || _expandedDashboardHwnd == IntPtr.Zero) return;
        _dashboardRegionUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _dashboardRegionUpdatePending = false;
            ApplyExpandedDashboardRegion();
        }));
    }

    private void ApplyExpandedDashboardRegion()
    {
        var dashboard = _expandedDashboardWindow;
        if (_expandedDashboardHwnd == IntPtr.Zero || dashboard == null || !dashboard.IsLoaded || dashboard.ActualWidth < 2) return;
        IntPtr region = IntPtr.Zero;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(dashboard);
            int width = Math.Max(2, (int)Math.Ceiling(dashboard.ActualWidth * dpi.DpiScaleX));
            int height = Math.Max(2, (int)Math.Ceiling(dashboard.ActualHeight * dpi.DpiScaleY));
            int radius = Math.Max(2, (int)Math.Round(28 * 2 * dpi.DpiScaleX));
            region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius);
            if (region == IntPtr.Zero) return;
            if (SetWindowRgn(_expandedDashboardHwnd, region, true) == 0)
            {
                _ = DeleteObject(region);
                region = IntPtr.Zero;
                Log.Debug("Could not round the expanded dashboard HWND: {Error}", Marshal.GetLastWin32Error());
            }
            else region = IntPtr.Zero; // SetWindowRgn owns the region after success.
        }
        catch (Exception ex) { Log.Debug(ex, "Could not apply the expanded dashboard native region"); }
        finally { if (region != IntPtr.Zero) _ = DeleteObject(region); }
    }

    private void ShowExpandedDashboard()
    {
        var dashboard = _expandedDashboardWindow;
        if (dashboard == null || _isClosing) return;
        PositionExpandedDashboard();
        if (dashboard.IsVisible)
        {
            EnsureExpandedDashboardTopmost();
            return; // Do not restart opacity animations or steal focus on each system tick.
        }

        dashboard.BeginAnimation(OpacityProperty, null);
        dashboard.Opacity = 0;
        // MainWindow has been shown by the time an interaction can expand the island.
        // Assign the owner here, not in CreateExpandedDashboardHost() during construction.
        if (dashboard.Owner == null && IsLoaded)
            dashboard.Owner = this;
        dashboard.Show();
        EnsureExpandedDashboardTopmost();
        if (_hwnd != IntPtr.Zero)
            _ = SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpShowWindow | SwpNoActivate);
        dashboard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        dashboard.Activate();
    }

    private void HideExpandedDashboard(bool immediate)
    {
        var dashboard = _expandedDashboardWindow;
        if (dashboard == null || !dashboard.IsVisible) return;
        dashboard.BeginAnimation(OpacityProperty, null);
        if (immediate)
        {
            dashboard.Opacity = 0;
            dashboard.Hide();
            dashboard.Opacity = 1;
            return;
        }
        var fade = new DoubleAnimation(dashboard.Opacity, 0, TimeSpan.FromMilliseconds(120))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) =>
        {
            if (_state == IslandState.Expanded || _pinned || _hover) return;
            dashboard.BeginAnimation(OpacityProperty, null);
            dashboard.Hide();
            dashboard.Opacity = 1;
        };
        dashboard.BeginAnimation(OpacityProperty, fade);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        SetNoActivate(true);
        bool nativeGlass = GlassMaterialService.ApplyDesktopAcrylic(_hwnd, out int glassResult, out bool glassFallback);
        Log.Information("Dynamic Island glass initialized. Applied={Applied}, CompatibilityFallback={Fallback}, HRESULT=0x{Result:X8}, Windows build={Build}",
            nativeGlass, glassFallback, glassResult, Environment.OSVersion.Version.Build);
        if (!nativeGlass)
            Log.Warning("Desktop Acrylic is unavailable. The island will remain lightly translucent without a fake opaque black fallback.");
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        if (!RegisterHotKey(_hwnd, 1, (uint)_set.HotkeyMod | MOD_NOREPEAT, (uint)_set.HotkeyVk)) Log.Warning("Primary hotkey registration failed. It may already be in use.");
        if (!RegisterHotKey(_hwnd, 2, 0x1 | 0x4 | MOD_NOREPEAT /*ALT+SHIFT+O*/, 0x4F)) Log.Warning("OCR hotkey registration failed. It may already be in use.");
        if (!RegisterHotKey(_hwnd, 3, 0x2 | 0x4 | MOD_NOREPEAT /*CTRL+SHIFT+I*/, 0x49)) Log.Warning("Island toggle hotkey registration failed. It may already be in use.");
        if (!RegisterHotKey(_hwnd, 4, 0x1 | 0x2 | MOD_NOREPEAT /*CTRL+ALT+SPACE*/, 0x20)) Log.Warning("Launchpad fallback hotkey registration failed. It may already be in use.");
        UpdateWindowsKeyHook();
        if (_set.ClipboardHistoryEnabled)
        {
            _clipboardListenerEnabled = AddClipboardFormatListener(_hwnd);
            if (!_clipboardListenerEnabled) Log.Warning("Could not register the Windows clipboard listener");
        }
        ScheduleIslandRegionUpdate();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        TryCleanup(() => { _expandedDashboardWindow?.Close(); _expandedDashboardWindow = null; _expandedDashboardHwnd = IntPtr.Zero; }, "Expanded dashboard window cleanup");
        TryCleanup(() => { _launchpadWindow?.Close(); _launchpadWindow = null; }, "Launchpad window cleanup");
        TryCleanup(() => { _windowsKeyHook?.Dispose(); _windowsKeyHook = null; }, "Windows key hook cleanup");
        TryCleanup(_tick.Stop, "Main update timer stop");
        TryCleanup(_collapse.Stop, "Collapse timer stop");
        TryCleanup(_mediaRefreshDebounce.Stop, "Media refresh debounce stop");
        TryCleanup(() => _fileOperationCancellation?.Cancel(), "File operation cancellation");
        TryCleanup(_wf.Stop, "Audio meter timer stop");
        TryCleanup(StopLoopbackCapture, "Loopback audio capture cleanup");

        if (_hwnd != IntPtr.Zero)
        {
            TryCleanup(() => UnregisterHotKey(_hwnd, 1), "Spotlight hotkey unregister");
            TryCleanup(() => UnregisterHotKey(_hwnd, 2), "OCR hotkey unregister");
            TryCleanup(() => UnregisterHotKey(_hwnd, 3), "Island toggle hotkey unregister");
            TryCleanup(() => UnregisterHotKey(_hwnd, 4), "Launchpad fallback hotkey unregister");
            if (_clipboardListenerEnabled)
                TryCleanup(() => RemoveClipboardFormatListener(_hwnd), "Clipboard listener unregister");
        }

        if (_hwndSource != null)
            TryCleanup(() => _hwndSource.RemoveHook(WndProc), "Window message hook removal");
        if (_session != null)
        {
            TryCleanup(() => _session.MediaPropertiesChanged -= OnMediaChanged, "Media properties event removal");
            TryCleanup(() => _session.PlaybackInfoChanged -= OnMediaChanged, "Media playback event removal");
            TryCleanup(() => _session.TimelinePropertiesChanged -= OnMediaChanged, "Media timeline event removal");
        }
        if (_mgr != null && _managerSessionChanged != null)
            TryCleanup(() => _mgr.CurrentSessionChanged -= _managerSessionChanged, "Media current-session event removal");
        if (_mgr != null && _managerSessionsChanged != null)
            TryCleanup(() => _mgr.SessionsChanged -= _managerSessionsChanged, "Media sessions-list event removal");

        TryCleanup(() => { if (_dev != null) _dev.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; }, "Audio volume notification cleanup");
        TryCleanup(() => { _dev?.Dispose(); _dev = null; }, "Audio endpoint cleanup");
        TryCleanup(() => { _micDevice?.Dispose(); _micDevice = null; }, "Microphone endpoint cleanup");
        TryCleanup(() => { _micEnum?.Dispose(); _micEnum = null; }, "Microphone enumerator cleanup");
        TryCleanup(() => { _enum?.Dispose(); _enum = null; }, "Audio enumerator cleanup");
        TryCleanup(() => { _tray?.Dispose(); _tray = null; }, "Tray icon cleanup");
        base.OnClosed(e);
    }

    private void ReapplyIslandGlass()
    {
        if (_isClosing || _hwnd == IntPtr.Zero) return;
        bool nativeGlass = GlassMaterialService.ApplyDesktopAcrylic(_hwnd, out int result, out bool fallback);
        if (!nativeGlass)
            Log.Warning("Could not restore a glass backdrop after a DWM composition change. HRESULT=0x{Result:X8}", result);
        else
            Log.Debug("Restored glass backdrop. CompatibilityFallback={Fallback}", fallback);
        ScheduleIslandRegionUpdate();
    }

    private void ScheduleIslandRegionUpdate()
    {
        if (_islandRegionUpdatePending || _hwnd == IntPtr.Zero) return;
        _islandRegionUpdatePending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _islandRegionUpdatePending = false;
            UpdateIslandWindowRegion();
        }), DispatcherPriority.Render);
    }

    private void UpdateIslandWindowRegion()
    {
        if (_hwnd == IntPtr.Zero || !IsLoaded || Island.ActualWidth < 2 || Island.ActualHeight < 2) return;
        IntPtr region = IntPtr.Zero;
        try
        {
            // Border fills the entire borderless HWND. Clip the *whole HWND* to one
            // rounded rectangle so DWM Acrylic cannot leave a stale rectangular slab.
            // SetWindowRgn coordinates are physical pixels relative to the HWND.
            var dpi = VisualTreeHelper.GetDpi(this);
            int width = Math.Max(2, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
            int height = Math.Max(2, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
            int ellipse = Math.Max(2, (int)Math.Round(Island.CornerRadius.TopLeft * 2 * dpi.DpiScaleX));
            region = CreateRoundRectRgn(0, 0, width + 1, height + 1, ellipse, ellipse);
            if (region == IntPtr.Zero) return;
            if (SetWindowRgn(_hwnd, region, true) == 0)
            {
                _ = DeleteObject(region);
                Log.Debug("Could not update the native Dynamic Island window region: {Error}", Marshal.GetLastWin32Error());
            }
            else
            {
                // SetWindowRgn owns the HRGN after a successful call.
                region = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not update the rounded Dynamic Island window region");
        }
        finally
        {
            if (region != IntPtr.Zero) _ = DeleteObject(region);
        }
    }

    static void TryCleanup(Action cleanup, string name)
    {
        try { cleanup(); }
        catch (Exception ex) { Log.Warning(ex, "{CleanupName} failed", name); }
    }

    void SetNoActivate(bool on)
    {
        var h = new WindowInteropHelper(this).Handle;
        int s = GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;
        s = on ? s | WS_EX_NOACTIVATE : s & ~WS_EX_NOACTIVATE;
        SetWindowLong(h, GWL_EXSTYLE, s);
    }

    IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x0312)
        {
            int hotkeyId = w.ToInt32();
            if (hotkeyId == 2) StartOcr();
            else if (hotkeyId == 3) ToggleIsland();
            else if (hotkeyId == 4) ToggleLaunchpad();
            else if (hotkeyId == 1) OpenSearch();
            handled = true;
        } // WM_HOTKEY
        else if (msg == 0x031E) // WM_DWMCOMPOSITIONCHANGED: reapply native glass after compositor restart.
        {
            Dispatcher.BeginInvoke(new Action(ReapplyIslandGlass), DispatcherPriority.Render);
        }
        else if (msg == 0x02E0) // WM_DPICHANGED
        {
            ScheduleIslandRegionUpdate();
        }
        else if (msg == 0x031D && _set.ClipboardHistoryEnabled)        // WM_CLIPBOARDUPDATE
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    var t = Clipboard.GetText();
                    if (!string.IsNullOrWhiteSpace(t)) { _clips.Remove(t); _clips.Insert(0, t); if (_clips.Count > 5) _clips.RemoveAt(5); }
                }
                else if (_set.ClipboardImageHistoryEnabled && Clipboard.ContainsImage())
                {
                    var img = Clipboard.GetImage();
                    if (img != null) { img.Freeze(); _clipImages.Insert(0, img); if (_clipImages.Count > 3) _clipImages.RemoveAt(3); }
                }
            }
            catch (Exception ex) { Log.Debug(ex, "Clipboard update could not be processed"); }
        }
        return IntPtr.Zero;
    }

    // ---------- Media ----------
    async Task InitMediaAsync()
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        if (_isClosing) return;
        _mgr = manager;
        _managerSessionChanged = (_, _) => Dispatcher.BeginInvoke(new Action(AttachSession));
        _managerSessionsChanged = (_, _) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isClosing) RefreshMediaSessionChoices();
        }));
        _mgr.CurrentSessionChanged += _managerSessionChanged;
        _mgr.SessionsChanged += _managerSessionsChanged;
        AttachSession();
    }

    void AttachSession() => AttachSession(_mgr?.GetCurrentSession());

    void AttachSession(GlobalSystemMediaTransportControlsSession? selectedSession)
    {
        if (_isClosing) return;
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnMediaChanged;
            _session.PlaybackInfoChanged -= OnMediaChanged;
            _session.TimelinePropertiesChanged -= OnMediaChanged;
        }
        _session = selectedSession;
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnMediaChanged;
            _session.PlaybackInfoChanged += OnMediaChanged;
            _session.TimelinePropertiesChanged += OnMediaChanged;
        }
        RefreshMediaSessionChoices();
        _ = UpdateMediaAsync();
    }

    void RefreshMediaSessionChoices()
    {
        _updatingMediaSessionCombo = true;
        try
        {
            _mediaSessions.Clear();
            MediaSessionCombo.Items.Clear();
            if (_mgr != null)
            {
                foreach (var session in _mgr.GetSessions())
                {
                    _mediaSessions.Add(session);
                    string appId;
                    try { appId = session.SourceAppUserModelId; }
                    catch { appId = "Media application"; }
                    var label = appId.Contains('!') ? appId[(appId.LastIndexOf('!') + 1)..] : appId;
                    if (string.IsNullOrWhiteSpace(label)) label = "Media application";
                    MediaSessionCombo.Items.Add(new ComboBoxItem { Content = label, Tag = session });
                }
            }
            var selected = MediaSessionCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => ReferenceEquals(item.Tag, _session));
            if (selected != null) MediaSessionCombo.SelectedItem = selected;
            MediaSessionCombo.Visibility = MediaSessionCombo.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (_session == null && MediaSessionCombo.Items.Count == 1 && MediaSessionCombo.Items[0] is ComboBoxItem onlySession && onlySession.Tag is GlobalSystemMediaTransportControlsSession)
            {
                // If Windows exposes a single media session but reports no current session, let the user select it explicitly.
                MediaSessionCombo.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) { Log.Debug(ex, "Could not enumerate media sessions"); }
        finally { _updatingMediaSessionCombo = false; }
    }

    void MediaSessionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingMediaSessionCombo) return;
        if (MediaSessionCombo.SelectedItem is ComboBoxItem { Tag: GlobalSystemMediaTransportControlsSession chosen } &&
            !ReferenceEquals(chosen, _session))
            AttachSession(chosen);
    }

    private void MediaSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isMediaSeeking = true;
    }

    private async void MediaSeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isMediaSeeking = false;
        var activeSession = _session;
        if (activeSession == null || !MediaSeekSlider.IsEnabled) return;
        try
        {
            var timeline = activeSession.GetTimelineProperties();
            long minimum = Math.Max(0, timeline.MinSeekTime.Ticks);
            long maximum = timeline.MaxSeekTime > timeline.MinSeekTime
                ? timeline.MaxSeekTime.Ticks
                : timeline.EndTime.Ticks;
            if (maximum <= minimum) return;
            long target = Math.Clamp((long)MediaSeekSlider.Value, minimum, maximum);
            bool accepted = await activeSession.TryChangePlaybackPositionAsync(target);
            if (!accepted) Toast("This media session does not allow seeking");
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Media seeking failed");
            Toast("Seeking is unavailable for this player");
        }
    }

    private static string FormatMediaTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{(int)value.TotalMinutes}:{value.Seconds:00}";
    }

    void OnMediaChanged(object? s, object e)
    {
        if (_isClosing) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isClosing) return;
            _mediaRefreshDebounce.Stop();
            _mediaRefreshDebounce.Start();
        }));
    }

    async Task UpdateMediaAsync()
    {
        try
        {
            var activeSession = _session;
            if (activeSession == null)
            {
                Dispatcher.Invoke(() =>
                {
                    if (_isClosing) return;
                    _playing = false;
                    _title = "";
                    TitleText.Text = "Nothing playing";
                    ArtistText.Text = "Start music or a video in a supported app";
                    MediaSourceText.Text = "READY";
                    PlayBtn.IsEnabled = NextButton.IsEnabled = PreviousButton.IsEnabled = false;
                    Progress.Value = 0;
                    MediaSeekSlider.IsEnabled = false;
                    MediaSeekSlider.Minimum = 0;
                    MediaSeekSlider.Maximum = 1;
                    MediaSeekSlider.Value = 0;
                    MediaTimeText.Text = "0:00 / 0:00";
                    ApplyArt(null);
                    SetWave(false);
                    Refresh();
                });
                return;
            }
            var props = await activeSession.TryGetMediaPropertiesAsync();
            var status = activeSession.GetPlaybackInfo().PlaybackStatus;
            BitmapImage? bmp = null;
            if (props.Thumbnail != null)
            {
                using var rs = await props.Thumbnail.OpenReadAsync();
                using var ms = new MemoryStream();
                await rs.AsStreamForRead().CopyToAsync(ms);
                ms.Position = 0;
                bmp = new BitmapImage();
                bmp.BeginInit(); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.StreamSource = ms; bmp.EndInit(); bmp.Freeze();
            }
            Dispatcher.Invoke(() =>
            {
                if (_isClosing || !ReferenceEquals(activeSession, _session)) return;
                _title = props.Title; TitleText.Text = string.IsNullOrWhiteSpace(props.Title) ? "Unknown title" : props.Title;
                ArtistText.Text = string.IsNullOrWhiteSpace(props.Artist) ? "Unknown artist" : props.Artist;
                MediaSourceText.Text = "FROM  " + FriendlyMediaSource(activeSession.SourceAppUserModelId);
                PlayBtn.IsEnabled = NextButton.IsEnabled = PreviousButton.IsEnabled = true;
                ApplyArt(bmp);
                _playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                PlayBtn.Content = _playing ? "\uE769" : "\uE768"; SetWave(_playing);
                Refresh();
            });
        }
        catch (Exception ex) { Log.Debug(ex, "Media session refresh failed"); }
    }

    private static string FriendlyMediaSource(string appId)
    {
        string value = (appId ?? string.Empty).ToLowerInvariant();
        if (value.Contains("spotify")) return "SPOTIFY";
        if (value.Contains("msedge") || value.Contains("edge")) return "MICROSOFT EDGE";
        if (value.Contains("chrome")) return "GOOGLE CHROME";
        if (value.Contains("firefox")) return "FIREFOX";
        if (value.Contains("vlc")) return "VLC";
        if (value.Contains("youtube")) return "YOUTUBE";
        if (value.Contains("music")) return "MUSIC PLAYER";
        if (string.IsNullOrWhiteSpace(appId)) return "MEDIA PLAYER";
        string leaf = appId.Split('!', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? appId;
        int dot = leaf.LastIndexOf('.');
        return (dot >= 0 && dot < leaf.Length - 1 ? leaf[(dot + 1)..] : leaf).Replace('_', ' ').ToUpperInvariant();
    }

    async void Play_Click(object s, RoutedEventArgs e) { if (_session != null) await _session.TryTogglePlayPauseAsync(); }
    async void Next_Click(object s, RoutedEventArgs e) { if (_session != null) await _session.TrySkipNextAsync(); }
    async void Prev_Click(object s, RoutedEventArgs e) { if (_session != null) await _session.TrySkipPreviousAsync(); }

    // ---------- Fullscreen detection (borderless games / F11 video) ----------
    static bool IsForegroundFullscreen(IntPtr self)
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == self) return false;
        var sb = new StringBuilder(64); GetClassName(h, sb, 64);
        var cls = sb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        if ((GetWindowLong(h, -16) & 0xC00000) != 0) return false;   // has a title bar => normal/maximized window
        if (!GetWindowRect(h, out var r)) return false;
        var mi = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(h, 2), ref mi)) return false;
        return r.L <= mi.Mon.L && r.T <= mi.Mon.T && r.R >= mi.Mon.R && r.B >= mi.Mon.B;
    }

    // ---------- Start with Windows ----------
    void Startup_Click(object s, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) throw new InvalidOperationException("The current-user startup registry key is unavailable.");
            if (StartupItem.IsChecked) key.SetValue("DynamicIsland", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("DynamicIsland", throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not update the Windows startup setting");
            MessageBox.Show("Could not update Start with Windows: " + ex.Message, "Dynamic Island",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            StartupItem.IsChecked = !StartupItem.IsChecked;
        }
    }

    // ---------- Drop shelf ----------
    void Island_DragEnter(object s, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; _collapse.Stop(); _hover = true; ShowTab(4); Refresh(); }
        e.Handled = true;
    }
    void Island_DragLeave(object s, DragEventArgs e) { _hover = false; _collapse.Start(); }
    void Island_Drop(object s, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var f in files)
                if ((File.Exists(f) || Directory.Exists(f)) && !_shelf.Contains(f, StringComparer.OrdinalIgnoreCase)) _shelf.Add(f);
        RenderShelf();
        e.Handled = true;
    }

    static ImageSource? FileIcon(string path)
    {
        try
        {
            using var ic = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (ic == null) return null;
            var bs = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bs.Freeze(); return bs;
        }
        catch { return null; }
    }

    void RenderShelf()
    {
        ShelfPanel.Children.Clear();
        ShelfPanel.Children.Add(new TextBlock { Text = $"SMART DROP ZONE · {_shelf.Count} item(s)", Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 220, 218, 235)), FontSize = 10, Margin = new Thickness(3, 0, 0, 8), Width = 535 });
        var clearShelf = new Button { Content = "Clear shelf", Style = (Style)FindResource("Ico"), Width = 78, Height = 26, FontSize = 9, Margin = new Thickness(0, -5, 0, 5) };
        clearShelf.Click += (_, _) => { _shelf.Clear(); RenderShelf(); };
        ShelfPanel.Children.Add(clearShelf);
        if (_shelf.Count == 0)
        {
            ShelfPanel.Children.Add(new TextBlock { Text = "Drop files here, drag them out anywhere", Foreground = new SolidColorBrush(Color.FromArgb(0x99, 255, 255, 255)), Margin = new Thickness(6, 22, 0, 0) });
            return;
        }
        foreach (var f in _shelf.ToList())
        {
            var sp = new StackPanel { Width = 62 };
            var ic = FileIcon(f);
            sp.Children.Add(ic != null ? new Image { Source = ic, Width = 28, Height = 28 } : new TextBlock { Text = "📄", FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(f), FontSize = 10, FontFamily = new FontFamily("Segoe UI"), Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(2, 4, 2, 0) });
            var b = new Button { Style = (Style)FindResource("Ico"), Width = 66, Height = 62, Content = sp, ToolTip = f };
            b.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(f) { UseShellExecute = true }); } catch { } };
            b.ContextMenu = ShelfMenu(f);
            b.PreviewMouseMove += (_, ev) => { if (ev.LeftButton == MouseButtonState.Pressed) DragDrop.DoDragDrop(b, new DataObject(DataFormats.FileDrop, new[] { f }), DragDropEffects.Copy); };
            ShelfPanel.Children.Add(b);
        }
    }

    // ---------- Settings / tray ----------
    Settings _set = new();
    TaskbarIcon? _tray;
    bool _userHidden;

    void CreateTray()
    {
        try
        {
            var menu = new ContextMenu();
            var settingsItem = new MenuItem { Header = "Settings…" };
            settingsItem.Click += (_, _) => Settings_Click(this, new RoutedEventArgs());
            menu.Items.Add(settingsItem);
            var toggle = new MenuItem { Header = "Show / hide island" };
            toggle.Click += (_, _) => { _userHidden = !_userHidden; Visibility = _userHidden ? Visibility.Hidden : Visibility.Visible; };
            var exit = new MenuItem { Header = "Exit" };
            exit.Click += (_, _) => Application.Current.Shutdown();
            AddModeItems(menu); menu.Items.Add(toggle); menu.Items.Add(exit);
            _tray = new TaskbarIcon { Icon = System.Drawing.SystemIcons.Application, ToolTipText = "Dynamic Island", ContextMenu = menu };
        }
        catch (Exception ex) { Log.Warning(ex, "Could not create the notification-area tray icon"); }
    }

    static string FormatCountdown(TimeSpan value) => $"{Math.Max(0, (int)value.TotalMinutes):00}:{Math.Max(0, value.Seconds):00}";
    static string FormatStopwatch(TimeSpan value) => $"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
    string PomoLabel() => $"⏱ {FormatCountdown(TimeSpan.FromMinutes(_set.PomoMinutes))}";

    void Pomo_Right(object s, MouseButtonEventArgs e)
    {
        int oldMinutes = _set.PomoMinutes;
        int[] opts = { 15, 25, 45, 50, 60 };
        _set.PomoMinutes = opts[(Array.IndexOf(opts, _set.PomoMinutes) + 1) % opts.Length];
        try
        {
            _settingsStore.Save(_set);
            if (!_pomoRunning) PomoBtn.Content = PomoLabel();
        }
        catch (Exception ex)
        {
            _set.PomoMinutes = oldMinutes;
            Log.Warning(ex, "Could not save Pomodoro duration");
            Toast("Could not save timer setting");
        }
        e.Handled = true;
    }

    // ---------- System monitor (CPU / RAM / network) ----------
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemStatus m);
    [StructLayout(LayoutKind.Sequential)]
    struct MemStatus { public uint Len, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt; }
    long _pi, _pk, _pu, _rx, _tx;
    DateTime _lastStatsSampleAt = DateTime.MinValue;
    double _cpu, _ram, _rxs, _txs;
    int _statsQueryRunning;

    void UpdateStats() => _ = UpdateStatsAsync();

    private async Task UpdateStatsAsync()
    {
        // NetworkInterface.GetIPv4Statistics can block briefly on a slow or disconnected adapter.
        // Keep it off the WPF dispatcher and prevent overlapping samples.
        if (Interlocked.Exchange(ref _statsQueryRunning, 1) != 0) return;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    if (GetSystemTimes(out long i, out long k, out long u))
                    {
                        long di = i - _pi, total = (k - _pk) + (u - _pu);
                        if (_pk != 0 && total > 0) _cpu = Math.Clamp(100.0 * (total - di) / total, 0, 100);
                        _pi = i; _pk = k; _pu = u;
                    }

                    var memory = new MemStatus { Len = (uint)Marshal.SizeOf<MemStatus>() };
                    if (GlobalMemoryStatusEx(ref memory)) _ram = memory.Load;

                    long rx = 0, tx = 0;
                    foreach (var network in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (network.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                            network.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                        try
                        {
                            var statistics = network.GetIPv4Statistics();
                            rx = rx > long.MaxValue - statistics.BytesReceived ? long.MaxValue : rx + statistics.BytesReceived;
                            tx = tx > long.MaxValue - statistics.BytesSent ? long.MaxValue : tx + statistics.BytesSent;
                        }
                        catch (Exception ex) { Log.Debug(ex, "Network statistics unavailable for {Interface}", network.Name); }
                    }

                    DateTime now = DateTime.UtcNow;
                    if (_lastStatsSampleAt != DateTime.MinValue)
                    {
                        double elapsed = Math.Max(0.1, (now - _lastStatsSampleAt).TotalSeconds);
                        _rxs = Math.Max(0, rx - _rx) / elapsed;
                        _txs = Math.Max(0, tx - _tx) / elapsed;
                    }
                    _rx = rx;
                    _tx = tx;
                    _lastStatsSampleAt = now;
                }
                catch (Exception ex) { Log.Debug(ex, "System statistics sampling failed"); }
            }).ConfigureAwait(false);

            if (_isClosing || Dispatcher.HasShutdownStarted) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isClosing) return;
                if (_tab == 5)
                {
                    SysCpu.Text = $"CPU  {_cpu:0}%"; CpuBar.Value = _cpu;
                    SysRam.Text = $"RAM  {_ram:0}%"; RamBar.Value = _ram;
                    SysNet.Text = $"↓ {FmtSpeed(_rxs)}     ↑ {FmtSpeed(_txs)}";
                    // UpdateGpuAsync owns its own 7-second throttle; call it on each monitor sample
                    // rather than relying on an artificial seconds-modulo intersection.
                    _ = UpdateGpuAsync();
                }
            });
        }
        catch (Exception ex) { Log.Debug(ex, "System monitor update could not be dispatched"); }
        finally { Interlocked.Exchange(ref _statsQueryRunning, 0); }
    }

    static string FmtSpeed(double b) => b >= 1048576 ? $"{b / 1048576:0.0} MB/s" : $"{b / 1024:0} KB/s";

    // ---------- Brightness: WMI for internal panels + best-effort DDC/CI for external displays ----------
    private void ChangeBrightness(int delta) => _ = ChangeBrightnessAsync(delta);

    private async Task ChangeBrightnessAsync(int delta)
    {
        try
        {
            var result = await Task.Run(() => ChangeBrightnessCore(delta));
            _osdText = result.Changed
                ? result.Percent >= 0 ? $"☀ {result.Percent}%" : "☀ Brightness updated"
                : "☀ Brightness unavailable";
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Brightness change failed");
            _osdText = "☀ Brightness unavailable";
        }
        _osdUntil = DateTime.Now.AddSeconds(1.6);
        Refresh();
    }

    private static (bool Changed, int Percent) ChangeBrightnessCore(int delta)
    {
        bool changed = false;
        int reportedPercent = -1;

        // Internal laptop panels. This path is preferred when firmware exposes WMI brightness.
        try
        {
            int current = -1;
            using (var searcher = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                foreach (System.Management.ManagementObject item in searcher.Get())
                {
                    current = Convert.ToInt32(item["CurrentBrightness"]);
                    break;
                }

            if (current >= 0)
            {
                int target = Math.Clamp(current + delta, 0, 100);
                using var methods = new System.Management.ManagementClass(@"root\WMI", "WmiMonitorBrightnessMethods", null);
                foreach (System.Management.ManagementObject item in methods.GetInstances())
                    item.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)target });
                changed = true;
                reportedPercent = target;
            }
        }
        catch (Exception ex) { Log.Debug(ex, "Internal display brightness WMI is unavailable"); }

        // External monitors. MCCS/DDC-CI support varies by display and cable; unsupported
        // displays are skipped, and all physical-monitor handles are always released.
        try
        {
            foreach (int percent in ChangeExternalMonitorBrightness(delta))
            {
                changed = true;
                if (reportedPercent < 0) reportedPercent = percent;
            }
        }
        catch (Exception ex) { Log.Debug(ex, "External display DDC/CI brightness is unavailable"); }

        return (changed, reportedPercent);
    }

    private delegate bool MonitorEnumCallback(IntPtr monitor, IntPtr deviceContext, IntPtr monitorRect, IntPtr userData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Description;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(IntPtr deviceContext, IntPtr clipRect, MonitorEnumCallback callback, IntPtr userData);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] PhysicalMonitor[] physicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint minimum, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint newBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] PhysicalMonitor[] physicalMonitors);

    private static List<int> ChangeExternalMonitorBrightness(int delta)
    {
        var changedValues = new List<int>();
        MonitorEnumCallback callback = (monitor, deviceContext, monitorRect, userData) =>
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out uint count) || count == 0 || count > 16)
                return true;

            var physicalMonitors = new PhysicalMonitor[(int)count];
            if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physicalMonitors)) return true;
            try
            {
                foreach (var physical in physicalMonitors)
                {
                    if (physical.Handle == IntPtr.Zero) continue;
                    if (!GetMonitorBrightness(physical.Handle, out uint minimum, out uint current, out uint maximum)) continue;
                    if (maximum <= minimum) continue;
                    int range = (int)(maximum - minimum);
                    uint step = (uint)Math.Max(1, Math.Round(range * Math.Abs(delta) / 100.0));
                    ulong candidate = delta >= 0
                        ? (ulong)current + step
                        : current > step ? (ulong)current - step : 0UL;
                    uint target = (uint)Math.Clamp(candidate, (ulong)minimum, (ulong)maximum);
                    if (SetMonitorBrightness(physical.Handle, target))
                        changedValues.Add((int)Math.Round(((double)target - minimum) * 100.0 / range));
                }
            }
            finally
            {
                _ = DestroyPhysicalMonitors(count, physicalMonitors);
            }
            return true;
        };

        _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return changedValues;
    }

    // ---------- Clipboard images ----------
    readonly List<BitmapSource> _clipImages = new();

    void RenderClipImages()
    {
        if (_clipImages.Count == 0) return;
        var wp = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var im in _clipImages)
        {
            var b = new Button { Style = (Style)FindResource("Ico"), Width = 64, Height = 44, Content = new Image { Source = im, MaxWidth = 58, MaxHeight = 38 } };
            b.Click += (_, _) => { try { Clipboard.SetImage(im); } catch { } };
            wp.Children.Add(b);
        }
        ClipPanel.Children.Add(wp);
    }

    // ---------- Visual helpers ----------
    void Highlight(int t)
    {
        var tabs = new[] { Tab0, Tab1, Tab2, Tab3, Tab4, Tab5, Tab6, Tab7, Tab8, Tab9 };
        for (int i = 0; i < tabs.Length; i++)
            tabs[i].Background = i == t ? new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)) : Brushes.Transparent;
    }

    void ApplyArt(BitmapImage? bmp)
    {
        ArtBorder.Background = bmp == null ? new SolidColorBrush(Color.FromRgb(34, 34, 34)) : new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
        ArtPlaceholder.Visibility = bmp == null ? Visibility.Visible : Visibility.Collapsed;
        var c = bmp == null ? Colors.White : Accent(bmp);
        var br = new SolidColorBrush(c);
        Progress.Foreground = br;
        MediaSeekSlider.Foreground = br;
        foreach (Rectangle r in Wave.Children) r.Fill = br;
    }

    static Color Accent(BitmapSource src)
    {
        var t = new TransformedBitmap(src, new ScaleTransform(8.0 / src.PixelWidth, 8.0 / src.PixelHeight));
        var f = new FormatConvertedBitmap(t, PixelFormats.Bgra32, null, 0);
        int n = f.PixelWidth * f.PixelHeight;
        var px = new byte[n * 4]; f.CopyPixels(px, f.PixelWidth * 4, 0);
        double r = 0, g = 0, b = 0;
        for (int i = 0; i < n; i++) { b += px[i * 4]; g += px[i * 4 + 1]; r += px[i * 4 + 2]; }
        r = r / n * 0.7 + 255 * 0.3; g = g / n * 0.7 + 255 * 0.3; b = b / n * 0.7 + 255 * 0.3; // keep it bright
        return Color.FromRgb((byte)r, (byte)g, (byte)b);
    }

    bool _waveOn;
    void SetWave(bool on)
    {
        bool shouldRun = on && _set.AudioMeterEnabled;
        if (shouldRun == _waveOn) return;
        _waveOn = shouldRun;
        if (_waveOn)
        {
            StartLoopbackCapture();
            _wf.Start();
        }
        else
        {
            _wf.Stop();
            StopLoopbackCapture();
        }
        Wave.Visibility = _waveOn ? Visibility.Visible : Visibility.Collapsed;
        CompactIcon.Visibility = _waveOn ? Visibility.Collapsed : Visibility.Visible;
        foreach (Rectangle rectangle in Wave.Children)
        {
            if (rectangle.RenderTransform is ScaleTransform transform)
            {
                transform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                transform.ScaleY = 0.2;
            }
        }
    }

    // ---------- Pomodoro ----------
    void Pomo_Click(object s, RoutedEventArgs e)
    {
        if (_pomoRunning)
        {
            _pomoLeft = _pomoEnd - DateTime.Now;
            if (_pomoLeft < TimeSpan.Zero) _pomoLeft = TimeSpan.Zero;
            _pomoRunning = false;
            _pomoHasStarted = _pomoLeft > TimeSpan.Zero;
        }
        else
        {
            if (!_pomoHasStarted || _pomoLeft <= TimeSpan.Zero)
            {
                _pomoLeft = TimeSpan.FromMinutes(_set.PomoMinutes);
                _pomoCompleted = false;
            }
            _pomoHasStarted = true;
            _pomoRunning = true;
            _pomoEnd = DateTime.Now.Add(_pomoLeft);
        }
        UpdateFocusPanel();
        PomoBtn.Content = _pomoRunning ? "⏹ " + FormatCountdown(_pomoLeft) : _pomoHasStarted ? "▶ " + FormatCountdown(_pomoLeft) : PomoLabel();
        Refresh();
    }

    void FocusPomoStart_Click(object s, RoutedEventArgs e) => Pomo_Click(s, e);

    void FocusPomoReset_Click(object s, RoutedEventArgs e)
    {
        _pomoRunning = false;
        _pomoHasStarted = false;
        _pomoCompleted = false;
        _pomoLeft = TimeSpan.FromMinutes(_set.PomoMinutes);
        PomoBtn.Content = PomoLabel();
        UpdateFocusPanel();
    }

    void StopwatchStart_Click(object s, RoutedEventArgs e)
    {
        if (_stopwatch.IsRunning) _stopwatch.Stop(); else _stopwatch.Start();
        UpdateFocusPanel();
    }

    void StopwatchReset_Click(object s, RoutedEventArgs e)
    {
        _stopwatch.Reset();
        UpdateFocusPanel();
    }

    void UpdateFocusPanel()
    {
        var shown = _pomoCompleted ? TimeSpan.Zero : _pomoRunning || _pomoHasStarted ? _pomoLeft : TimeSpan.FromMinutes(_set.PomoMinutes);
        FocusPomoText.Text = FormatCountdown(shown);
        FocusPomoStatus.Text = _pomoRunning ? "Stay with this session" : _pomoCompleted ? "Session complete · Take a short break" : _pomoHasStarted ? "Paused · Resume when ready" : "Ready when you are";
        FocusPomoStartButton.Content = _pomoRunning ? "Pause focus" : _pomoHasStarted ? "Resume focus" : "Start focus";
        FocusPomoProgress.Value = _pomoCompleted ? 100 : _pomoHasStarted ? Math.Clamp(100 - shown.TotalSeconds / (_set.PomoMinutes * 60.0) * 100, 0, 100) : 0;
        StopwatchText.Text = FormatStopwatch(_stopwatch.Elapsed);
        StopwatchStartButton.Content = _stopwatch.IsRunning ? "Pause" : "Start";
        StopwatchStatus.Text = _stopwatch.IsRunning ? "Running" : _stopwatch.Elapsed == TimeSpan.Zero ? "Ready" : "Paused";
    }

    void UpdatePinButton()
    {
        PinButton.ToolTip = _pinned ? "Unpin island" : "Keep island expanded";
        PinButton.Background = _pinned
            ? new SolidColorBrush(Color.FromArgb(0x38, 190, 195, 205))
            : Brushes.Transparent;
    }

    void Pin_Click(object sender, RoutedEventArgs e)
    {
        _pinned = !_pinned;
        _hover = false;
        SetNoActivate(!_pinned);
        UpdatePinButton();
        Refresh();
    }

    void Collapse_Click(object sender, RoutedEventArgs e)
    {
        _pinned = false; _hover = false; SetNoActivate(true);
        UpdatePinButton();
        Refresh();
    }

    void ToggleIsland()
    {
        if (_searchOpen) { CloseSearch(); return; }
        if (_userHidden) { _userHidden = false; Visibility = Visibility.Visible; }
        _pinned = !_pinned;
        if (_pinned) { SetNoActivate(false); ApplyModeTab(); }
        else { _hover = false; SetNoActivate(true); }
        UpdatePinButton();
        Refresh();
    }

    void ContextMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string mode) return;
        var old = _set.Mode; _set.Mode = mode;
        try { _settingsStore.Save(_set); ApplyModeTab(); Refresh(); }
        catch (Exception ex) { _set.Mode = old; Log.Warning(ex, "Could not change mode from context menu"); Toast("Could not save mode"); }
    }

    void CalendarRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadCalendarAsync();

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_searchOpen) CloseSearch();
        else if (_pinned) { _pinned = false; _hover = false; SetNoActivate(true); UpdatePinButton(); Refresh(); }
        else return;
        e.Handled = true;
    }

    // ---------- Tabs ----------
    void Tab_Click(object s, RoutedEventArgs e) => ShowTab(int.Parse((string)((Button)s).Tag));

    void ShowTab(int t)
    {
        _tab = t; Highlight(t);
        HeaderSubtitle.Text = t switch
        {
            0 => "Home — now playing, favorites and open apps",
            1 => "Your pinned Home Dock shortcuts",
            2 => "Your recent clipboard items",
            3 => "Find apps, files and quick answers",
            4 => "Drop, organize and transform files",
            5 => "A live view of your system",
            6 => "Sound, connectivity and device controls",
            7 => "Active downloads and file progress",
            8 => "Focus timer and stopwatch",
            9 => "Upcoming events from your calendar",
            _ => "Your desktop, at a glance"
        };
        MediaPanel.Visibility = t == 0 ? Visibility.Visible : Visibility.Collapsed;
        AppsContainer.Visibility = t == 1 ? Visibility.Visible : Visibility.Collapsed;
        ClipPanel.Visibility = t == 2 ? Visibility.Visible : Visibility.Collapsed;
        SearchPanel.Visibility = t == 3 ? Visibility.Visible : Visibility.Collapsed;
        ShelfScroll.Visibility = t == 4 ? Visibility.Visible : Visibility.Collapsed;
        SysPanel.Visibility = t == 5 ? Visibility.Visible : Visibility.Collapsed;
        MixScroll.Visibility = t == 6 ? Visibility.Visible : Visibility.Collapsed;
        ProgressScroll.Visibility = t == 7 ? Visibility.Visible : Visibility.Collapsed;
        FocusPanel.Visibility = t == 8 ? Visibility.Visible : Visibility.Collapsed;
        CalendarPanel.Visibility = t == 9 ? Visibility.Visible : Visibility.Collapsed;
        if (t == 0) RefreshHomeDock();
        if (t == 1) RefreshApps();
        if (t == 2) RenderClips();
        if (t == 3) OpenSearch();
        if (t == 4) RenderShelf();
        if (t == 6) RenderControlCenter();
        if (t == 7) RenderDownloads();
        if (t == 8) UpdateFocusPanel();
        if (t == 9) RenderCalendar();
    }

    // ---------- Personal Launchpad (user-pinned apps only) ----------
    void RefreshApps()
    {
        if (!IsInitialized || AppsPanel == null) return;
        AppsPanel.Children.Clear();
        var paths = (_set.PinnedApps ?? new List<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToList();
        string signature = string.Join("|", paths);
        if (signature == _launchpadSignature && AppsPanel.Children.Count > 0) return;
        _launchpadSignature = signature;

        LaunchpadCountText.Text = paths.Count == 0
            ? "Add the apps and shortcuts you want at hand"
            : $"{paths.Count} pinned app{(paths.Count == 1 ? "" : "s")}";

        foreach (var path in paths)
            AppsPanel.Children.Add(CreatePinnedAppButton(path));

        if (paths.Count == 0)
        {
            AppsPanel.Children.Add(new TextBlock
            {
                Text = "Your Launchpad is empty. Choose Add app to pin an .EXE, .LNK or .URL shortcut.",
                FontFamily = new FontFamily("Tahoma"), Foreground = new SolidColorBrush(Color.FromRgb(151, 153, 164)),
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Width = 570, Margin = new Thickness(8, 22, 0, 0)
            });
        }
    }

    void AddLaunchpadApp_Click(object sender, RoutedEventArgs e) => BrowseAndAddLaunchpadApps();
    void OpenLaunchpad_Click(object sender, RoutedEventArgs e) => ToggleLaunchpad();

    void BrowseAndAddLaunchpadApps()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add apps to Launchpad",
            Filter = "Applications and shortcuts (*.exe;*.lnk;*.url;*.appref-ms)|*.exe;*.lnk;*.url;*.appref-ms|All files (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) AddPinnedApps(dialog.FileNames);
    }

    void AddPinnedApps(IReadOnlyList<string> paths)
    {
        int added = 0;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path))) continue;
            string fullPath;
            try { fullPath = System.IO.Path.GetFullPath(path); }
            catch { continue; }
            if (_set.PinnedApps.Contains(fullPath, StringComparer.OrdinalIgnoreCase)) continue;
            if (_set.PinnedApps.Count >= 80) { Toast("Dock is full (80 apps max)"); break; }
            _set.PinnedApps.Add(fullPath);
            var catalogEntry = _set.LaunchpadApps.FirstOrDefault(app => app.Kind == "Path" &&
                app.Target.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            if (catalogEntry != null) catalogEntry.IsFavorite = true;
            added++;
        }
        if (added > 0) SaveSettingsAndRefreshApps();
        else if (paths.Count > 0) Toast("No new shortcuts were added");
    }

    void RemovePinnedApp(string path)
    {
        _set.PinnedApps.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        foreach (var app in _set.LaunchpadApps.Where(app => app.Kind == "Path" &&
                     app.Target.Equals(path, StringComparison.OrdinalIgnoreCase)))
            app.IsFavorite = false;
        SaveSettingsAndRefreshApps();
    }

    void LaunchPinnedApp(string path)
    {
        if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            return;
        }
        if (!File.Exists(path)) throw new FileNotFoundException("The shortcut no longer exists.", path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }


    async Task<LaunchpadSearchResponse> SearchLaunchpadAsync(string query, CancellationToken cancellationToken)
    {
        var indexed = await _windowsSearchService.SearchAsync(query, cancellationToken);
        if (!_searchIndexLoaded && !cancellationToken.IsCancellationRequested)
            await LoadSearchIndexAsync();
        var results = indexed.Results.ToList();
        var seen = new HashSet<string>(results.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);

        // Merge the app/shortcut index maintained by the app. This keeps Start Menu
        // links discoverable even if a user has excluded that folder from indexing.
        foreach (var item in _searchApps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= 80) break;
            if (!item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !System.IO.Path.GetFileName(item.Path).Contains(query, StringComparison.CurrentCultureIgnoreCase))
                continue;
            if (!File.Exists(item.Path) && !Directory.Exists(item.Path)) continue;
            if (!seen.Add(item.Path)) continue;
            results.Add(new LaunchpadSearchResult(item.Name, item.Path, GetLaunchpadItemType(item.Path), ""));
        }

        foreach (var app in _set.LaunchpadApps.Where(app => !app.IsHidden))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= 80) break;
            if (!app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !app.Target.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (!seen.Add(app.Target)) continue;
            results.Insert(0, new LaunchpadSearchResult(app.Name, app.Target, "Application", app.Kind));
        }

        foreach (var path in _set.PinnedApps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.Count >= 80) break;
            string name = Directory.Exists(path) ? new DirectoryInfo(path).Name : System.IO.Path.GetFileNameWithoutExtension(path);
            if (!name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                !System.IO.Path.GetFileName(path).Contains(query, StringComparison.CurrentCultureIgnoreCase))
                continue;
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            if (!seen.Add(path)) continue;
            results.Add(new LaunchpadSearchResult(name, path, GetLaunchpadItemType(path), ""));
        }

        // Exact paths are useful for files in folders that are not part of the index.
        if (File.Exists(query) || Directory.Exists(query))
        {
            string fullPath;
            try { fullPath = System.IO.Path.GetFullPath(query); } catch { fullPath = query; }
            if (seen.Add(fullPath))
            {
                string name = Directory.Exists(fullPath) ? new DirectoryInfo(fullPath).Name : System.IO.Path.GetFileName(fullPath);
                results.Insert(0, new LaunchpadSearchResult(name, fullPath, GetLaunchpadItemType(fullPath), ""));
            }
        }

        return new LaunchpadSearchResponse(results.Take(80).ToArray(), indexed.WindowsIndexAvailable, indexed.Diagnostic);
    }

    static string GetLaunchpadItemType(string path)
    {
        if (Directory.Exists(path)) return "Folder";
        string extension = System.IO.Path.GetExtension(path);
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) return "Application";
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return "Shortcut";
        if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase)) return "Internet shortcut";
        return string.IsNullOrWhiteSpace(extension) ? "File" : extension.TrimStart('.').ToUpperInvariant() + " file";
    }

    private Task RefreshInstalledAppCatalogAsync()
    {
        if (_isClosing) return Task.CompletedTask;
        if (_catalogRefreshTask is { IsCompleted: false }) return _catalogRefreshTask;
        _catalogRefreshTask = RefreshInstalledAppCatalogCoreAsync();
        return _catalogRefreshTask;
    }

    private async Task RefreshInstalledAppCatalogCoreAsync()
    {
        try { await RefreshInstalledAppCatalogImplementationAsync(); }
        catch (Exception ex) { Log.Warning(ex, "Installed application catalog refresh failed"); }
    }

    private async Task RefreshInstalledAppCatalogImplementationAsync()
    {
        var discovered = await _installedAppCatalogService.DiscoverAsync();
        if (_isClosing) return;

        var previous = _set.LaunchpadApps.ToDictionary(app => app.Id, app => app, StringComparer.OrdinalIgnoreCase);
        var merged = new List<LaunchpadAppEntry>(discovered.Count + previous.Count + _set.PinnedApps.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // New discoveries are appended after the user's existing layout. This keeps
        // custom drag ordering stable when Windows installs or registers another app.
        int nextOrder = previous.Values.Select(app => app.SortOrder).DefaultIfEmpty(-1).Max() + 1;
        foreach (var found in discovered)
        {
            if (!seen.Add(found.Id)) continue;
            if (previous.TryGetValue(found.Id, out var saved))
            {
                saved.Name = found.Name;
                saved.Target = found.Target;
                saved.Kind = found.Kind;
                if (string.IsNullOrWhiteSpace(saved.Category) || saved.Category == "Other")
                    saved.Category = found.Category;
                saved.SortOrder = Math.Max(0, saved.SortOrder);
                merged.Add(saved);
            }
            else
            {
                found.SortOrder = nextOrder++;
                found.IsCustom = false;
                merged.Add(found);
            }
        }

        // Keep custom entries and user-organized/favorited entries even if their installer
        // temporarily disappears or an app is currently unavailable.
        foreach (var saved in previous.Values)
        {
            if (seen.Contains(saved.Id)) continue;
            bool stillExists = saved.Kind.Equals("Aumid", StringComparison.OrdinalIgnoreCase) ||
                               (File.Exists(saved.Target) || Directory.Exists(saved.Target));
            if (saved.IsCustom || saved.IsFavorite || !string.IsNullOrWhiteSpace(saved.CustomIconPath) ||
                saved.FolderId != null || stillExists)
            {
                merged.Add(saved);
                seen.Add(saved.Id);
            }
        }

        // Migrate the older pinned-path list into the full Launchpad catalog so it is
        // preserved as a favorite after automatic app discovery is enabled.
        foreach (string path in _set.PinnedApps.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            if (!File.Exists(path) && !Directory.Exists(path)) continue;
            string id = InstalledAppCatalogService.CreateId("Path", path);
            if (seen.Contains(id))
            {
                var existing = merged.FirstOrDefault(app => app.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (existing != null) existing.IsFavorite = true;
                continue;
            }
            string name = Directory.Exists(path) ? new DirectoryInfo(path).Name : System.IO.Path.GetFileNameWithoutExtension(path);
            merged.Add(new LaunchpadAppEntry
            {
                Id = id, Name = name, Target = path, Kind = "Path",
                Category = InstalledAppCatalogService.GuessCategory(name),
                IsFavorite = true, IsCustom = true, SortOrder = merged.Count, DateAddedUtc = DateTime.UtcNow
            });
            seen.Add(id);
        }

        _set.LaunchpadApps = merged;
        _settingsStore.Save(_set);
        _appCatalogLoaded = true;
        _launchpadSignature = "\0";
        _dockIconCache.Clear();
        RefreshApps();
        _launchpadWindow?.RefreshApps();
        _launchpadWindow?.PreloadIcons(_set.LaunchpadApps.Where(app => !app.IsHidden)
            .OrderBy(app => app.SortOrder).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase));
        _launchpadWindow?.PrepareFirstPage();
        if (_tab == 0) RefreshHomeDock();
    }

    private void SaveLaunchpadSettings()
    {
        _settingsStore.Save(_set);
        _launchpadSignature = "\0";
        _dockIconCache.Clear();
        RefreshApps();
        RefreshHomeDock();
    }

    private void LaunchCatalogApp(LaunchpadAppEntry app)
    {
        if (app.Kind.Equals("Aumid", StringComparison.OrdinalIgnoreCase))
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add("shell:AppsFolder\\" + app.Target);
            Process.Start(start);
            return;
        }
        if (Directory.Exists(app.Target))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{app.Target}\"") { UseShellExecute = true });
            return;
        }
        if (!File.Exists(app.Target)) throw new FileNotFoundException("The application shortcut no longer exists.", app.Target);
        Process.Start(new ProcessStartInfo(app.Target) { UseShellExecute = true });
    }

    private LaunchpadWindow EnsureLaunchpadWindow()
    {
        if (_launchpadWindow != null) return _launchpadWindow;
        _launchpadWindow = new LaunchpadWindow(
            _set,
            SaveLaunchpadSettings,
            LaunchCatalogApp,
            SearchLaunchpadAsync,
            RefreshInstalledAppCatalogAsync);
        _launchpadWindow.Closed += (_, _) => _launchpadWindow = null;
        return _launchpadWindow;
    }

    void ToggleLaunchpad()
    {
        if (_isClosing) return;
        if (!_appCatalogLoaded) _ = RefreshInstalledAppCatalogAsync();
        var launchpad = EnsureLaunchpadWindow();
        if (launchpad.IsVisible) launchpad.Dismiss();
        else launchpad.Present();
    }

    void UpdateWindowsKeyHook()
    {
        if (_set.UseWindowsKeyLaunchpad)
        {
            if (_windowsKeyHook != null) return;
            var hook = new WindowsKeyTapHook();
            hook.WindowsKeyTapped += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ToggleLaunchpad));
            if (hook.TryInstall(out int errorCode))
                _windowsKeyHook = hook;
            else
            {
                hook.Dispose();
                Log.Warning("Could not install the Windows-key Launchpad hook. Win key alone will open Start. Win32 error: {ErrorCode}", errorCode);
            }
        }
        else
        {
            _windowsKeyHook?.Dispose();
            _windowsKeyHook = null;
            _launchpadWindow?.Close();
            _launchpadWindow = null;
        }
    }

    private void RefreshHomeDock()
    {
        if (!IsInitialized || HomeDockPanel == null || _isClosing) return;
        if (Interlocked.Exchange(ref _dockRefreshRunning, 1) != 0)
        {
            Interlocked.Exchange(ref _dockRefreshPending, 1);
            return;
        }
        _ = RefreshHomeDockAsync();
    }

    private async Task RefreshHomeDockAsync()
    {
        try
        {
            do
            {
                Interlocked.Exchange(ref _dockRefreshPending, 0);
                if (_isClosing) return;

                // Snapshot settings and pinned entries on the UI thread. Window enumeration,
                // process metadata access and catalog matching are performed off-dispatcher.
                var entries = BuildPinnedDockEntries();
                var catalogSnapshot = _set.LaunchpadApps.Select(app => app.Clone()).ToList();
                var openEntries = await Task.Run(() => EnumerateOpenDockEntries(entries, catalogSnapshot));
                if (_isClosing || Dispatcher.HasShutdownStarted) return;

                entries.AddRange(openEntries.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase));
                await Dispatcher.InvokeAsync(() => RenderHomeDock(entries));
            }
            while (Interlocked.Exchange(ref _dockRefreshPending, 0) != 0 && !_isClosing);
        }
        catch (Exception ex) { Log.Debug(ex, "Home Dock refresh failed"); }
        finally
        {
            Interlocked.Exchange(ref _dockRefreshRunning, 0);
            if (Interlocked.Exchange(ref _dockRefreshPending, 0) != 0 && !_isClosing)
                RefreshHomeDock();
        }
    }

    private List<DockEntry> BuildPinnedDockEntries()
    {
        var entries = new List<DockEntry>();
        var byTarget = new Dictionary<string, DockEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in _set.PinnedApps.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var catalog = _set.LaunchpadApps.FirstOrDefault(app => app.Kind == "Path" &&
                app.Target.Equals(path, StringComparison.OrdinalIgnoreCase));
            string name = catalog?.Name ?? (Directory.Exists(path) ? new DirectoryInfo(path).Name : System.IO.Path.GetFileNameWithoutExtension(path));
            var entry = new DockEntry
            {
                Id = InstalledAppCatalogService.CreateId("Path", path), Name = name,
                Target = path, Kind = "Path", IsPinned = true,
                IsFavorite = catalog?.IsFavorite == true, CatalogEntry = catalog
            };
            byTarget[path] = entry;
            entries.Add(entry);
        }

        foreach (var app in _set.LaunchpadApps.Where(app => app.IsFavorite && !app.IsHidden)
                     .OrderBy(app => app.SortOrder).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (app.Kind == "Path")
            {
                if (byTarget.TryGetValue(app.Target, out var existing))
                {
                    existing.CatalogEntry = app;
                    existing.IsFavorite = true;
                }
                else
                {
                    var entry = new DockEntry
                    {
                        Id = app.Id, Name = app.Name, Target = app.Target, Kind = app.Kind,
                        IsPinned = true, IsFavorite = true, CatalogEntry = app
                    };
                    byTarget[app.Target] = entry;
                    entries.Add(entry);
                }
            }
            else if (app.Kind == "Aumid" && !entries.Any(entry => entry.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(new DockEntry
                {
                    Id = app.Id, Name = app.Name, Target = app.Target, Kind = "Aumid",
                    IsPinned = true, IsFavorite = true, CatalogEntry = app
                });
            }
        }
        return entries;
    }

    private static List<DockEntry> EnumerateOpenDockEntries(List<DockEntry> pinnedEntries, List<LaunchpadAppEntry> catalogApps)
    {
        var openEntries = new List<DockEntry>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if ((GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            int length = GetWindowTextLength(hWnd);
            if (length <= 0 || length > 512) return true;
            var titleBuilder = new StringBuilder(length + 1);
            if (GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity) <= 0) return true;
            string title = titleBuilder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title)) return true;
            var classBuilder = new StringBuilder(128);
            _ = GetClassName(hWnd, classBuilder, classBuilder.Capacity);
            string className = classBuilder.ToString();
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "DV2ControlHost") return true;

            uint owningThreadId = GetWindowThreadProcessId(hWnd, out uint processId);
            if (owningThreadId == 0 || processId == 0 || processId == (uint)Environment.ProcessId) return true;
            string? executable = null;
            string processName = "Application";
            try
            {
                using var process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
                if (processName.Equals("DynamicIsland", StringComparison.OrdinalIgnoreCase)) return true;
                try { executable = process.MainModule?.FileName; } catch { }
            }
            catch { return true; }
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return true;

            var pinned = pinnedEntries.FirstOrDefault(entry => entry.Kind == "Path" &&
                string.Equals(entry.Target, executable, StringComparison.OrdinalIgnoreCase));
            if (pinned == null)
            {
                string processKey = NormalizeDockName(processName);
                string titleKey = NormalizeDockName(title);
                pinned = pinnedEntries.FirstOrDefault(entry =>
                {
                    if (!entry.IsPinned) return false;
                    string pinnedKey = NormalizeDockName(entry.Name);
                    if (pinnedKey.Length < 3) return false;
                    return pinnedKey == processKey || pinnedKey.Contains(processKey, StringComparison.OrdinalIgnoreCase) ||
                           (titleKey.Length >= 3 && titleKey.Contains(pinnedKey, StringComparison.OrdinalIgnoreCase));
                });
            }
            if (pinned != null)
            {
                pinned.WindowHandle = hWnd;
                pinned.WindowTitle = title;
                return true;
            }

            string processKeyForCatalog = NormalizeDockName(processName);
            string titleKeyForCatalog = NormalizeDockName(title);
            var catalogMatch = catalogApps.FirstOrDefault(app =>
            {
                if (app.IsHidden) return false;
                string appKey = NormalizeDockName(app.Name);
                if (appKey.Length < 3) return false;
                return appKey == processKeyForCatalog ||
                       (titleKeyForCatalog.Length >= 3 && titleKeyForCatalog.Contains(appKey, StringComparison.OrdinalIgnoreCase));
            });

            bool isAppFrame = processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
            bool alreadyListed = catalogMatch != null
                ? openEntries.Any(entry => entry.CatalogEntry?.Id.Equals(catalogMatch.Id, StringComparison.OrdinalIgnoreCase) == true)
                : isAppFrame
                    ? openEntries.Any(entry => entry.Kind == "AppFrame" && NormalizeDockName(entry.WindowTitle ?? string.Empty) == titleKeyForCatalog)
                    : openEntries.Any(entry => string.Equals(entry.Target, executable, StringComparison.OrdinalIgnoreCase));
            if (alreadyListed) return true;

            openEntries.Add(new DockEntry
            {
                Id = catalogMatch?.Id ?? (isAppFrame ? "running:appframe:" + titleKeyForCatalog : "running:" + executable.ToLowerInvariant()),
                Name = catalogMatch?.Name ?? FriendlyDockName(processName, title),
                Target = catalogMatch?.Target ?? executable,
                Kind = catalogMatch?.Kind ?? (isAppFrame ? "AppFrame" : "Path"),
                WindowHandle = hWnd, WindowTitle = title, IsPinned = false, CatalogEntry = catalogMatch
            });
            return true;
        }, IntPtr.Zero);
        return openEntries;
    }

    private void RenderHomeDock(List<DockEntry> entries)
    {
        if (_isClosing || HomeDockPanel == null) return;
        HomeDockPanel.Children.Clear();
        int pinnedCount = entries.Count(entry => entry.IsPinned);
        int runningCount = entries.Count(entry => entry.WindowHandle != IntPtr.Zero);
        HomeDockCount.Text = $"{pinnedCount} pinned · {runningCount} open";

        if (entries.Count == 0)
        {
            HomeDockPanel.Children.Add(new TextBlock
            {
                Text = "Pin apps from Launchpad or open a desktop app to see it here.",
                FontFamily = new FontFamily("Tahoma"), FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(140, 145, 157)),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
            });
            return;
        }

        bool separatorAdded = false;
        foreach (var entry in entries)
        {
            if (!entry.IsPinned && !separatorAdded && pinnedCount > 0)
            {
                HomeDockPanel.Children.Add(new Border
                {
                    Width = 1, Height = 42, Background = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)),
                    Margin = new Thickness(7, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center
                });
                separatorAdded = true;
            }
            HomeDockPanel.Children.Add(CreateHomeDockButton(entry));
        }
    }

    private static string FriendlyDockName(string processName, string windowTitle)
    {
        string key = processName.ToLowerInvariant();
        if (key is "applicationframehost" or "explorer") return windowTitle;
        return key switch
        {
            "chrome" => "Google Chrome",
            "msedge" => "Microsoft Edge",
            "firefox" => "Firefox",
            "code" => "Visual Studio Code",
            "devenv" => "Visual Studio",
            "vlc" => "VLC",
            "spotify" => "Spotify",
            "discord" => "Discord",
            _ => processName.Replace('_', ' ')
        };
    }

    private static string NormalizeDockName(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private Button CreateHomeDockButton(DockEntry entry)
    {
        ImageSource? icon = null;
        string cacheKey = entry.CatalogEntry?.CustomIconPath ?? entry.Target ?? entry.Id;
        if (_dockIconCache.TryGetValue(cacheKey, out var cached)) icon = cached;
        else
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(entry.CatalogEntry?.CustomIconPath) && File.Exists(entry.CatalogEntry.CustomIconPath))
                {
                    var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                    image.UriSource = new Uri(entry.CatalogEntry.CustomIconPath, UriKind.Absolute); image.DecodePixelWidth = 64; image.EndInit(); image.Freeze(); icon = image;
                }
                else if (entry.Kind == "Aumid") icon = IconForShellPath("shell:AppsFolder\\" + entry.Target);
                else if (!string.IsNullOrWhiteSpace(entry.Target)) icon = IconForPath(entry.Target);
            }
            catch (Exception ex) { Log.Debug(ex, "Could not load dock icon for {DockItem}", entry.Name); }
            _dockIconCache[cacheKey] = icon;
        }

        var content = new StackPanel { Width = 66, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var iconHost = new Grid { Width = 42, Height = 42, Margin = new Thickness(0, 0, 0, 3) };
        if (icon != null)
            iconHost.Children.Add(new Image { Source = icon, Width = 34, Height = 34, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        else
            iconHost.Children.Add(new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(Color.FromArgb(0x35, 255, 255, 255)), Child = new TextBlock { Text = string.IsNullOrWhiteSpace(entry.Name) ? "•" : entry.Name[..1].ToUpperInvariant(), FontFamily = new FontFamily("Segoe UI"), FontSize = 19, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
        if (entry.WindowHandle != IntPtr.Zero)
            iconHost.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(Color.FromRgb(222, 225, 232)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -1) });
        content.Children.Add(iconHost);
        content.Children.Add(new TextBlock { Text = entry.Name, FontFamily = new FontFamily("Tahoma"), FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(221, 223, 230)), TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Width = 64 });

        var button = new Button { Style = (Style)FindResource("Ico"), Width = 72, Height = 70, Padding = new Thickness(2), Margin = new Thickness(1, 0, 1, 0), Content = content, Background = Brushes.Transparent, ToolTip = entry.WindowHandle != IntPtr.Zero ? $"{entry.Name}\n{entry.WindowTitle}" : entry.Name };
        button.Click += (_, _) => ActivateDockEntry(entry);
        var menu = new ContextMenu();
        var pin = new MenuItem { Header = entry.IsPinned ? "Remove from Dock" : "Pin to Dock" };
        pin.Click += (_, _) =>
        {
            if (entry.IsPinned)
            {
                if (entry.CatalogEntry != null)
                {
                    entry.CatalogEntry.IsFavorite = false;
                    if (entry.CatalogEntry.Kind == "Path") RemovePinnedApp(entry.CatalogEntry.Target);
                    else SaveLaunchpadSettings();
                }
                else if (!string.IsNullOrWhiteSpace(entry.Target)) RemovePinnedApp(entry.Target);
                RefreshHomeDock();
            }
            else if (entry.CatalogEntry != null)
            {
                entry.CatalogEntry.IsFavorite = true;
                SaveLaunchpadSettings();
                RefreshHomeDock();
            }
            else if (!string.IsNullOrWhiteSpace(entry.Target))
            {
                AddPinnedApps(new[] { entry.Target });
                RefreshHomeDock();
            }
        };
        menu.Items.Add(pin);
        if (entry.WindowHandle != IntPtr.Zero)
        {
            var close = new MenuItem { Header = "Close window" };
            close.Click += (_, _) => { try { _ = PostMessageClose(entry.WindowHandle); } catch (Exception ex) { Log.Debug(ex, "Could not close dock window"); } };
            menu.Items.Add(close);
        }
        button.ContextMenu = menu;
        return button;
    }

    private void ActivateDockEntry(DockEntry entry)
    {
        try
        {
            if (entry.WindowHandle != IntPtr.Zero)
            {
                _ = ShowWindow(entry.WindowHandle, 9 /* SW_RESTORE */);
                _ = SetForegroundWindow(entry.WindowHandle);
                return;
            }
            if (entry.CatalogEntry != null) LaunchCatalogApp(entry.CatalogEntry);
            else if (!string.IsNullOrWhiteSpace(entry.Target)) LaunchPinnedApp(entry.Target);
        }
        catch (Exception ex) { Log.Warning(ex, "Could not activate dock item {DockItem}", entry.Name); Toast("Could not open app"); }
    }

    private static bool PostMessageClose(IntPtr hWnd) => PostMessage(hWnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    private static ImageSource? IconForShellPath(string shellPath)
    {
        try
        {
            var info = new DockShellFileInfo();
            IntPtr result = SHGetFileInfo(shellPath, 0, out info, (uint)Marshal.SizeOf<DockShellFileInfo>(), 0x000000100 | 0x000000000);
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(64, 64));
                bitmap.Freeze(); return bitmap;
            }
            finally { _ = DestroyIcon(info.Icon); }
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DockShellFileInfo
    {
        public IntPtr Icon; public int IconIndex; public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    Button CreatePinnedAppButton(string path)
    {
        var icon = IconForPath(path);
        string appName = Directory.Exists(path) ? new DirectoryInfo(path).Name : System.IO.Path.GetFileNameWithoutExtension(path);
        bool exists = File.Exists(path) || Directory.Exists(path);
        var cardContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (icon != null)
            cardContent.Children.Add(new Image { Source = icon, Width = 34, Height = 34, Margin = new Thickness(0, 2, 0, 5) });
        else
            cardContent.Children.Add(new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromArgb(0x2C, 194, 198, 207)),
                Child = new TextBlock { Text = string.IsNullOrWhiteSpace(appName) ? "•" : appName[..1].ToUpperInvariant(), FontFamily = new FontFamily("Tahoma"), Language = System.Windows.Markup.XmlLanguage.GetLanguage("ar-JO"), FontSize = 20, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
        cardContent.Children.Add(new TextBlock { Text = appName, FontFamily = new FontFamily("Tahoma"), Language = System.Windows.Markup.XmlLanguage.GetLanguage("ar-JO"), FontSize = 10, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Width = 82, TextAlignment = TextAlignment.Center });
        var button = new Button
        {
            Style = (Style)FindResource("Ico"), Width = 94, Height = 82, Margin = new Thickness(4),
            ToolTip = exists ? path : "Missing shortcut: " + path, IsEnabled = exists,
            Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255)), Content = cardContent
        };
        button.Click += (_, _) =>
        {
            try { LaunchPinnedApp(path); }
            catch (Exception ex) { Log.Warning(ex, "Could not launch Launchpad app {AppPath}", path); Toast("Could not launch app"); }
        };
        var menu = new ContextMenu();
        var remove = new MenuItem { Header = "Remove from Launchpad" };
        remove.Click += (_, _) => RemovePinnedApp(path);
        menu.Items.Add(remove);
        if (exists)
        {
            var openLocation = new MenuItem { Header = Directory.Exists(path) ? "Open folder" : "Open file location" };
            openLocation.Click += (_, _) => { try { Process.Start("explorer.exe", Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\""); } catch (Exception ex) { Log.Debug(ex, "Could not open app location"); } };
            menu.Items.Add(openLocation);
        }
        button.ContextMenu = menu;
        return button;
    }

    void SaveSettingsAndRefreshApps()
    {
        try
        {
            _settingsStore.Save(_set);
            _launchpadSignature = "\0";
            RefreshApps();
            _ = LoadSearchIndexAsync();
            _launchpadWindow?.RefreshApps();
        }
        catch (Exception ex) { Log.Error(ex, "Could not save Launchpad applications"); Toast("Could not save Launchpad"); }
    }

    ImageSource? IconForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            string extension = System.IO.Path.GetExtension(path);
            if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase))
                return IconForShellPath(path);

            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) { Log.Debug(ex, "Could not extract application icon from {AppPath}", path); return null; }
    }

    // ---------- Clipboard ----------
    void RenderClips()
    {
        ClipPanel.Children.Clear();
        var clipHeader = new DockPanel { Margin = new Thickness(2, 0, 2, 8) };
        clipHeader.Children.Add(new TextBlock { Text = "RECENT COPIES · Stored for this session", Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 220, 218, 235)), FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        var clearButton = new Button { Content = "Clear history", Style = (Style)FindResource("Ico"), Width = 90, Height = 28, FontSize = 10 };
        clearButton.Click += (_, _) => { _clips.Clear(); _clipImages.Clear(); RenderClips(); Toast("Clipboard history cleared"); };
        DockPanel.SetDock(clearButton, Dock.Right); clipHeader.Children.Add(clearButton); ClipPanel.Children.Add(clipHeader);
        RenderClipImages();
        if (_clips.Count == 0 && _clipImages.Count == 0) ClipPanel.Children.Add(new TextBlock { Text = "Nothing copied yet. Copy text or an image in any app and it will appear here.", Foreground = Brushes.Gray, Margin = new Thickness(4, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
        foreach (var c in _clips.Take(_clipImages.Count > 0 ? 3 : 5))
        {
            var one = c.Replace("\r", " ").Replace("\n", " ");
            var b = new Button { Style = (Style)FindResource("Ico"), Width = double.NaN, Height = 22, HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 12, FontFamily = new FontFamily("Segoe UI"), Padding = new Thickness(8, 0, 8, 0),
                                 Content = one.Length > 52 ? one[..52] + "…" : one };
            b.Click += (_, _) => { try { Clipboard.SetText(c); } catch { } };
            ClipPanel.Children.Add(b);
        }
    }

    // ---------- Spotlight search ----------
    void OpenSearch()
    {
        _pinned = true; _searchOpen = true; _tab = 3; Highlight(3);
        UpdatePinButton();
        ShowTabVisualOnly();
        SetNoActivate(false);
        Refresh();
        Activate();
        Dispatcher.BeginInvoke(() => { SearchBox.Text = ""; SearchBox.Focus(); Keyboard.Focus(SearchBox); }, DispatcherPriority.Input);
    }

    void ShowTabVisualOnly()
    {
        MediaPanel.Visibility = ClipPanel.Visibility = SysPanel.Visibility = MixScroll.Visibility = ProgressScroll.Visibility = FocusPanel.Visibility = CalendarPanel.Visibility = AppsContainer.Visibility = ShelfScroll.Visibility = Visibility.Collapsed;
        SearchPanel.Visibility = Visibility.Visible;
    }

    void CloseSearch() { _searchOpen = false; _pinned = false; SetNoActivate(true); UpdatePinButton(); ShowTab(0); Refresh(); }

    async Task LoadSearchIndexAsync()
    {
        try
        {
            var pinnedPaths = _set.PinnedApps.ToArray();
            bool includeFiles = _set.SearchFilesEnabled;
            var items = await Task.Run(() =>
            {
                var found = new List<(string Name, string Path)>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var folders = new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
                }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

                foreach (var folder in folders)
                {
                    foreach (var pattern in new[] { "*.lnk", "*.url" })
                    {
                        try
                        {
                            foreach (var path in Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Take(800))
                            {
                                if (!seen.Add(path)) continue;
                                var name = System.IO.Path.GetFileNameWithoutExtension(path);
                                if (!string.IsNullOrWhiteSpace(name)) found.Add((name, path));
                            }
                        }
                        catch (Exception ex) { Log.Debug(ex, "Could not index Start Menu shortcuts in {Folder}", folder); }
                    }
                }

                foreach (var path in pinnedPaths)
                {
                    if (!File.Exists(path) || !seen.Add(path)) continue;
                    var name = System.IO.Path.GetFileNameWithoutExtension(path);
                    if (!string.IsNullOrWhiteSpace(name)) found.Add((name, path));
                }

                if (includeFiles && found.Count < 3200)
                {
                    var fileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".mp4", ".mkv", ".mp3", ".wav", ".zip", ".7z", ".exe" };
                    var commonFolders = new[]
                    {
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
                    }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

                    foreach (var folder in commonFolders)
                    {
                        if (found.Count >= 3200) break;
                        try
                        {
                            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Take(900))
                            {
                                if (found.Count >= 3200) break;
                                if (!fileExtensions.Contains(System.IO.Path.GetExtension(path)) || !seen.Add(path)) continue;
                                var name = System.IO.Path.GetFileName(path);
                                if (!string.IsNullOrWhiteSpace(name)) found.Add((name, path));
                            }
                        }
                        catch (Exception ex) { Log.Debug(ex, "Could not index files in {Folder}", folder); }
                    }
                }

                return found.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            });

            if (_isClosing) return;
            _searchApps.Clear();
            _searchApps.AddRange(items);
            _searchIndexLoaded = true;
            if (_pinned && !string.IsNullOrWhiteSpace(SearchBox.Text)) UpdateSearchResults();
        }
        catch (Exception ex) { Log.Warning(ex, "Spotlight application and file index failed"); }
    }

    void SearchBox_TextChanged(object s, TextChangedEventArgs e)
    {
        bool hasArabic = SearchBox.Text.Any(ch => (ch >= '\u0600' && ch <= '\u06FF') || (ch >= '\u0750' && ch <= '\u077F') || (ch >= '\u08A0' && ch <= '\u08FF'));
        SearchBox.FlowDirection = hasArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        SearchBox.TextAlignment = hasArabic ? TextAlignment.Right : TextAlignment.Left;
        SearchBox.Language = System.Windows.Markup.XmlLanguage.GetLanguage(hasArabic ? "ar-JO" : "en-US");
        UpdateSearchResults();
    }

    void ClearSpotlight_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
    }

    void UpdateSearchResults()
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSpotlightButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        var query = SearchBox.Text.Trim();
        SearchResultsPanel.Children.Clear();
        _currentSearchMatches.Clear();
        if (query.Length == 0) { ResultText.Text = ""; return; }

        var math = TryMath(query);
        if (math != null) { ResultText.Text = "= " + math + "  ·  Press Enter to copy"; return; }

        _currentSearchMatches.AddRange(_searchApps
            .Where(app => app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                          System.IO.Path.GetFileName(app.Path).Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Take(6));

        foreach (var app in _currentSearchMatches)
        {
            var content = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Left };
            content.Children.Add(new TextBlock { Text = app.Name, FontFamily = new FontFamily("Tahoma"), Language = System.Windows.Markup.XmlLanguage.GetLanguage("ar-JO"), Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            content.Children.Add(new TextBlock { Text = app.Path, FontFamily = new FontFamily("Tahoma"), Language = System.Windows.Markup.XmlLanguage.GetLanguage("ar-JO"), Foreground = new SolidColorBrush(Color.FromArgb(0x99, 255, 255, 255)), FontSize = 9, TextTrimming = TextTrimming.CharacterEllipsis });
            var button = new Button
            {
                Style = (Style)FindResource("Ico"), Width = double.NaN, Height = 38,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 3, 8, 3), Content = content,
                Background = new SolidColorBrush(Color.FromArgb(0x16, 255, 255, 255)),
                ToolTip = app.Path
            };
            var selected = app;
            button.Click += (_, _) => LaunchSearchPath(selected.Path);
            SearchResultsPanel.Children.Add(button);
        }

        if (_currentSearchMatches.Count > 0)
            ResultText.Text = $"Apps & files · {_currentSearchMatches.Count} result(s) · Enter to open first";
        else if (File.Exists(query) || Directory.Exists(query) || TryGetWebUri(query, out _))
            ResultText.Text = "Press Enter to open this path or website";
        else
            ResultText.Text = !_searchIndexLoaded ? "Building your app and file index…" : "No matching result. Try a full path or website.";
    }

    static bool TryGetWebUri(string value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
        {
            uri = absolute;
            return true;
        }

        bool looksLikeHost = value.Contains('.') && !value.Any(char.IsWhiteSpace) &&
                             !value.Contains('\\') && !value.StartsWith('/') &&
                             !Regex.IsMatch(value, @"^[A-Za-z]:");
        if (looksLikeHost && Uri.TryCreate("https://" + value, UriKind.Absolute, out var web))
        {
            uri = web;
            return true;
        }

        uri = null!;
        return false;
    }

    void LaunchSearchPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); CloseSearch(); }
        catch (Exception ex) { Log.Warning(ex, "Spotlight could not open {Target}", path); ResultText.Text = "Couldn't open: " + System.IO.Path.GetFileName(path); }
    }

    void SearchBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CloseSearch(); e.Handled = true; }
        else if (e.Key == Key.Enter)
        {
            var query = SearchBox.Text.Trim();
            var math = TryMath(query);
            if (math != null) { try { Clipboard.SetText(math); } catch (Exception ex) { Log.Debug(ex, "Could not copy calculation result"); } ResultText.Text = "= " + math + "  (copied)"; e.Handled = true; return; }
            if (_currentSearchMatches.Count > 0) { LaunchSearchPath(_currentSearchMatches[0].Path); e.Handled = true; return; }
            if (File.Exists(query) || Directory.Exists(query)) { LaunchSearchPath(query); e.Handled = true; return; }
            if (TryGetWebUri(query, out var uri))
            {
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); CloseSearch(); }
                catch (Exception ex) { Log.Warning(ex, "Could not open Spotlight website"); ResultText.Text = "Couldn't open website"; }
                e.Handled = true; return;
            }
            ResultText.Text = "No result to open. Choose an application or enter a full path.";
            e.Handled = true;
        }
    }

    static string? TryMath(string t)
    {
        if (!Regex.IsMatch(t, @"^[\d\s\.\+\-\*/\(\)%]+$") || !Regex.IsMatch(t, @"[\+\-\*/%]")) return null;
        try { return new DataTable().Compute(t, null)?.ToString(); } catch { return null; }
    }

    // ---------- Privacy dots (mic / camera) ----------
    static bool InUse(string cap)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{cap}");
            return k != null && Scan(k, 2);
        }
        catch { return false; }
    }

    static bool Scan(RegistryKey k, int depth)
    {
        foreach (var n in k.GetSubKeyNames())
        {
            using var s = k.OpenSubKey(n);
            if (s == null) continue;
            if (s.GetValue("LastUsedTimeStart") is long a && s.GetValue("LastUsedTimeStop") is long b && a > 0 && b == 0) return true;
            if (depth > 1 && Scan(s, depth - 1)) return true;
        }
        return false;
    }

    // ---------- Tick ----------
    void OnTick()
    {
        _secs++;
        if (_pomoRunning)
        {
            _pomoLeft = _pomoEnd - DateTime.Now;
            if (_pomoLeft <= TimeSpan.Zero)
            {
                _pomoRunning = false; _pomoHasStarted = false; _pomoCompleted = true; _pomoLeft = TimeSpan.Zero;
                System.Media.SystemSounds.Exclamation.Play();
                PomoBtn.Content = "✓ Done"; Toast("Focus session complete");
            }
            else PomoBtn.Content = $"⏹ {FormatCountdown(_pomoLeft)}";
        }
        if (_session != null)
        {
            try
            {
                var tl = _session.GetTimelineProperties();
                if (tl.EndTime > TimeSpan.Zero)
                {
                    var playbackInfo = _session.GetPlaybackInfo();
                    TimeSpan position = tl.Position;
                    if (playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing &&
                        tl.LastUpdatedTime != default)
                    {
                        // GSMTC reports a position as of LastUpdatedTime. Extrapolate locally
                        // between timeline events so the seek thumb and time label move smoothly.
                        TimeSpan elapsed = DateTimeOffset.UtcNow - tl.LastUpdatedTime;
                        if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(5))
                            position += elapsed;
                    }
                    position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, tl.StartTime.Ticks, tl.EndTime.Ticks));
                    TimeSpan elapsedPosition = position - tl.StartTime;
                    TimeSpan duration = tl.EndTime - tl.StartTime;
                    Progress.Value = duration.TotalSeconds > 0
                        ? Math.Clamp(elapsedPosition.TotalSeconds / duration.TotalSeconds * 100, 0, 100)
                        : 0;
                    long minimum = Math.Max(tl.StartTime.Ticks, tl.MinSeekTime.Ticks);
                    long maximum = tl.MaxSeekTime > tl.MinSeekTime ? tl.MaxSeekTime.Ticks : tl.EndTime.Ticks;
                    if (maximum > minimum)
                    {
                        MediaSeekSlider.Minimum = minimum;
                        MediaSeekSlider.Maximum = maximum;
                        if (!_isMediaSeeking) MediaSeekSlider.Value = Math.Clamp((double)position.Ticks, minimum, maximum);
                        MediaSeekSlider.IsEnabled = true;
                    }
                    else MediaSeekSlider.IsEnabled = false;
                    MediaTimeText.Text = $"{FormatMediaTime(elapsedPosition)} / {FormatMediaTime(duration)}";
                }
                else
                {
                    MediaSeekSlider.IsEnabled = false;
                    MediaTimeText.Text = "LIVE / LIVE";
                }
            }
            catch (Exception ex) { Log.Debug(ex, "Media timeline update failed"); }
        }
        if (_secs > 0 && _secs % 900 == 0) _ = LoadSearchIndexAsync();
        if (_secs % 4 == 0 && _tab == 0 && _state == IslandState.Expanded)
            RefreshHomeDock();
        if (_secs % 5 == 0)
        {
            MicDot.Visibility = _set.ShowPrivacyIndicators && InUse("microphone") ? Visibility.Visible : Visibility.Collapsed;
            CamDot.Visibility = _set.ShowPrivacyIndicators && InUse("webcam") ? Visibility.Visible : Visibility.Collapsed;
        }
        HeaderClock.Text = DateTime.Now.ToString("ddd · h:mm tt");
        UpdateFocusPanel();
        SHQueryUserNotificationState(out int q);
        bool fullscreen = _set.HideOnFullscreen && (q == 3 || IsForegroundFullscreen(_hwnd));
        bool presenting = _set.HideOnPresentation && q == 4;
        bool shouldHide = _userHidden || fullscreen || presenting;
        Visibility = shouldHide ? Visibility.Hidden : Visibility.Visible;
        if (shouldHide) HideExpandedDashboard(immediate: true);
        else if (_state == IslandState.Expanded) ShowExpandedDashboard();

        string bat = GetSystemPowerStatus(out var ps)
            ? (ps.Percent == 255 ? "🔌" : $"🔋{ps.Percent}%{(ps.AC == 1 ? "⚡" : "")}")
            : "🔋 --";
        if (_set.ShowSystemStats && _tab == 5 && _state == IslandState.Expanded && _secs % 3 == 0) UpdateStats();
        TickFeatures();
        CompactStatus.Text = GetSystemPowerStatus(out var compactPower) && compactPower.Percent != 255 ? $"{compactPower.Percent}%" : "";
        if (_set.ShowSystemStats && GetSystemPowerStatus(out var batteryStatus) && batteryStatus.Percent != 255)
        {
            SysBattery.Text = $"{batteryStatus.Percent}%{(batteryStatus.AC == 1 ? " · Charging" : " remaining")}";
            BatteryBar.Value = batteryStatus.Percent;
        }
        else { SysBattery.Text = "Battery unavailable"; BatteryBar.Value = 0; }
        StatusText.Text = _set.ShowSystemStats ? $"{(System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable() ? "● Online" : "○ Offline")}   {bat}   CPU {_cpu:0}%   RAM {_ram:0}%" : $"{(System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable() ? "● Online" : "○ Offline")}   {bat}";
        Refresh();
    }

    // ---------- Hover / scroll ----------
    void Island_MouseEnter(object s, MouseEventArgs e)
    {
        _collapse.Stop();
        if (_set.ExpandOnHover && _set.Mode != "Minimal") _hover = true;
        IslandPointerGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.24, TimeSpan.FromMilliseconds(180))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        Refresh();
    }

    void Island_MouseLeave(object s, MouseEventArgs e)
    {
        _hover = false;
        _collapse.Start();
        IslandPointerGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.12, TimeSpan.FromMilliseconds(420))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void Island_MouseMove(object sender, MouseEventArgs e)
    {
        if (_islandPointerGlowBrush is not { } glow) return;
        Point point = e.GetPosition(Island);
        double x = Math.Clamp(point.X / Math.Max(1, Island.ActualWidth), 0.03, 0.97);
        double y = Math.Clamp(point.Y / Math.Max(1, Island.ActualHeight), 0.03, 0.97);
        glow.Center = new Point(x, y);
        glow.GradientOrigin = new Point(Math.Clamp(x - 0.035, 0, 1), Math.Clamp(y - 0.045, 0, 1));
    }

    void Island_Click(object sender, MouseButtonEventArgs e)
    {
        // Let buttons and sliders keep their own interaction; a click on the pill
        // surface itself toggles the expanded island.
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current != null && !ReferenceEquals(current, Island))
        {
            if (current is Button || current is Slider || current is TextBox || current is ComboBox)
                return;
            current = VisualTreeHelper.GetParent(current);
        }
        ToggleIsland();
        e.Handled = true;
    }
    void Exit_Click(object s, RoutedEventArgs e) => Application.Current.Shutdown();

    private void ApplyGlassTint()
    {
        if (FindResource("IslandBackground") is not LinearGradientBrush brush || brush.GradientStops.Count < 3) return;
        // GlassTint now controls a subtle tint, not opacity of a black surface.
        // 0 = almost clear; 100 = gently smoked glass. Desktop Acrylic remains visible.
        int tint = Math.Clamp(_set.GlassTint, 0, 100);
        int alpha = 2 + (int)Math.Round(tint * 0.10);
        byte top = (byte)Math.Clamp(alpha + 3, 3, 16);
        byte middle = (byte)Math.Clamp(alpha - 1, 1, 10);
        byte bottom = (byte)Math.Clamp(alpha + 5, 5, 20);
        brush.GradientStops[0].Color = Color.FromArgb(top, 24, 29, 36);
        brush.GradientStops[1].Color = Color.FromArgb(middle, 18, 23, 30);
        brush.GradientStops[2].Color = Color.FromArgb(bottom, 26, 31, 38);
        ApplyExpandedDashboardTint();
    }

    void Settings_Click(object s, RoutedEventArgs e)
    {
        // Edit a copy so Cancel never mutates the live settings object.
        var pendingSettings = _set.Clone();
        var dialog = new SettingsWindow(pendingSettings) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        try
        {
            bool clipboardWasEnabled = _set.ClipboardHistoryEnabled;
            string previousIcsUrl = _set.IcsUrl;
            _settingsStore.Save(pendingSettings);
            _set = pendingSettings;
            ApplyGlassTint();
            _launchpadWindow?.ApplyGlassTint();
            UpdateWindowsKeyHook();
            _launchpadSignature = "\0";
            RefreshApps();
            _launchpadWindow?.RefreshApps();
            if (!string.Equals(previousIcsUrl, _set.IcsUrl, StringComparison.Ordinal))
            {
                _events.Clear();
                _calText = "";
                _ = LoadCalendarAsync();
            }

            if (clipboardWasEnabled != _set.ClipboardHistoryEnabled && _hwnd != IntPtr.Zero)
            {
                if (_set.ClipboardHistoryEnabled)
                {
                    _clipboardListenerEnabled = AddClipboardFormatListener(_hwnd);
                    if (!_clipboardListenerEnabled) Log.Warning("Could not register the Windows clipboard listener");
                }
                else
                {
                    if (_clipboardListenerEnabled) RemoveClipboardFormatListener(_hwnd);
                    _clipboardListenerEnabled = false;
                }
            }

            Top = _set.TopOffset;
            PomoBtn.Content = _pomoRunning ? $"⏹ {FormatCountdown(_pomoLeft)}" : PomoLabel();
            if (!_set.ClipboardHistoryEnabled) _clips.Clear();
            if (!_set.ClipboardImageHistoryEnabled) _clipImages.Clear();
            if (!_set.ShowPrivacyIndicators) { MicDot.Visibility = Visibility.Collapsed; CamDot.Visibility = Visibility.Collapsed; }
            if (!_set.AudioMeterEnabled) SetWave(false);
            else if (_playing) SetWave(true);

            ApplyModeTab();
            if (_tab == 7) RenderDownloads();
            _ = LoadSearchIndexAsync();
            Refresh();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Settings save or apply failed");
            MessageBox.Show("Settings could not be fully applied. Check the log for details.\n\n" + ex.Message,
                "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void Island_MouseWheel(object s, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { ChangeBrightness(e.Delta > 0 ? 10 : -10); e.Handled = true; return; }
        AdjustVolume(e.Delta > 0 ? 0.02f : -0.02f);
        e.Handled = true;
    }

    // ---------- State machine + animation ----------
    void Refresh()
    {
        bool osd = DateTime.Now < _osdUntil;
        CompactIcon.Text = osd ? "●" : _fileOperationActive ? "↻" : _pomoRunning ? "◷" : _playing ? "♫" : _dlText.Length > 0 ? "↓" : _calText.Length > 0 ? "▣" : "•";
        CompactIcon.Visibility = _waveOn ? Visibility.Collapsed : Visibility.Visible;
        CompactText.Text = osd ? _osdText
            : _fileOperationActive ? $"{_fileOperationName} · {_fileOperationPercent:0}%"
            : _pomoRunning ? FormatCountdown(_pomoLeft)
            : _playing ? _title
            : _dlText.Length > 0 ? _dlText
            : _calText.Length > 0 ? _calText
            : DateTime.Now.ToString("h:mm tt");
        var next = (_hover || _pinned) ? IslandState.Expanded
                 : (_pomoRunning || _playing || osd || _fileOperationActive || _dlText != "" || _calText != "") ? IslandState.Compact : IslandState.Idle;
        if (next == _state)
        {
            if (next == IslandState.Expanded && !_userHidden && Visibility == Visibility.Visible && _expandedDashboardWindow?.IsVisible != true)
                ShowExpandedDashboard();
            return;
        }
        _state = next;
        // The pill HWND never grows into a large dark rectangle. The workspace is a
        // separate rounded acrylic window that appears just below the capsule.
        var (w, h) = next switch
        {
            IslandState.Expanded => (260.0, 38.0),
            IslandState.Compact => (260.0, 38.0),
            _ => (132.0, 38.0)
        };
        bool exp = next == IslandState.Expanded;
        var ease = new SpringEase { Overshoot = false };
        var dur = TimeSpan.FromMilliseconds(300);
        BeginAnimation(WidthProperty, new DoubleAnimation(w, dur) { EasingFunction = ease });
        BeginAnimation(HeightProperty, new DoubleAnimation(h, dur) { EasingFunction = ease });
        ExpandedPanel.IsHitTestVisible = exp;
        if (exp) ShowExpandedDashboard();
        else HideExpandedDashboard(immediate: false);
        ExpandedPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(exp ? 1 : 0, TimeSpan.FromMilliseconds(exp ? 190 : 90)) { BeginTime = TimeSpan.FromMilliseconds(exp ? 30 : 0) });
        var fade = new DoubleAnimation(exp ? 0 : 1, TimeSpan.FromMilliseconds(exp ? 90 : 220)) { BeginTime = TimeSpan.FromMilliseconds(exp ? 0 : 120) };
        CompactText.BeginAnimation(OpacityProperty, fade);
        Wave.BeginAnimation(OpacityProperty, fade.Clone());
        if (exp && _tab == 1) RefreshApps();
        if (exp && _tab == 2) RenderClips();
        if (exp && _tab == 7) RenderDownloads();
        if (exp && _tab == 8) UpdateFocusPanel();
        if (exp && _tab == 9) RenderCalendar();
    }
}

// Spring-like easing: slight overshoot when growing, critically damped when shrinking
public class SpringEase : EasingFunctionBase
{
    public bool Overshoot { get; set; }
    public SpringEase() { EasingMode = EasingMode.EaseIn; }
    protected override double EaseInCore(double t) =>
        Overshoot ? 1 - Math.Exp(-7 * t) * Math.Cos(8 * t) : 1 - Math.Exp(-9 * t) * (1 + 9 * t);
    protected override Freezable CreateInstanceCore() => new SpringEase { Overshoot = Overshoot };
}

