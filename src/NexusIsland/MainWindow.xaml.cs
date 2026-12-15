using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Nexus.Core;
using NexusIsland.Modules;
using NexusIsland.Platform;
// WPF project also imports WinForms globally (tray icon); pin WPF types explicitly.
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPath = System.Windows.Shapes.Path;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace NexusIsland;

/// <summary>
/// The island shell. Owns the floating window, its visual states and animations,
/// and orchestrates the built-in modules. Platform work lives in Platform/,
/// feature logic in Modules/, pure logic in Nexus.Core (unit-tested).
/// </summary>
public partial class MainWindow : Window
{
    private sealed record StateSize(double Width, double Height, double Radius);

    private static readonly Dictionary<IslandState, StateSize> Sizes = new()
    {
        [IslandState.Idle] = new(240, 44, 22),
        [IslandState.Focus] = new(150, 36, 18),
        [IslandState.Hover] = new(340, 52, 26),
        [IslandState.Notification] = new(360, 64, 28),
        // DEV-9: 600 → 636 — the Home summary line measured 634px of content
        // (media playing, all system rows); +12 headroom over the flush fit.
        [IslandState.Expanded] = new(430, 636, 24),
        [IslandState.Hidden] = new(240, 44, 22),
    };

    private readonly SettingsStore _settingsStore = new();
    /// <summary>Shared SQLite storage (clipboard module owns the instance).</summary>
    private SqliteStorage Db => _clipboardModule.Storage;
    private IslandSettings _settings = new();

    private readonly SystemModule _systemModule = new();
    private readonly MediaModule _mediaModule = new();
    private readonly ClipboardModule _clipboardModule = new();
    private readonly LauncherModule _launcherModule = new();
    private readonly NotificationsModule _notificationsModule = new();
    private readonly ModuleRegistry _registry = new();
    private readonly IsolatedModuleHost _isolatedHost = new();
    // DEV-7: supplier reads the live setting (assigned in the ctor — a field
    // initializer lambda may not touch _settings, CS0236).
    private readonly DevProjectService _devService;
    // DEV-7 review: only the newest dev-panel refresh may repaint — a slow
    // expand-triggered load must not overwrite the folder pick's fresher one.
    private int _devRefreshGeneration;
    // DEV-8: effective repo path from the last applied dev snapshot —
    // what the "Открыть папку" button opens (null until first refresh).
    private string? _lastDevRepoPath;
    // PLACEMENT-1: monitor the island currently sits on (-1 = unknown yet).
    // Reposition computes the effective index and records it here; the 1s
    // tick compares against it to decide whether a follow-move is needed.
    // Review note: the tick's "-1 = learn without jumping" branch is
    // failure-recovery only — OnLoaded's Reposition normally sets this
    // first, so startup/toggle-on intentionally position immediately.
    private int _effectiveMonitorIndex = -1;
    private readonly SecretStore _secretStore = new();
    private readonly UpdateService _updateService = new();
    private string? _stagedUpdateVersion;

    private IslandState _state = IslandState.Idle;
    private IReadOnlyList<string> _failedHotkeys = Array.Empty<string>();
    private IslandState _stateBeforeNotification = IslandState.Idle;
    private bool _hiddenByFullscreen;
    private bool _loadingSettings;
    private bool _settingVolume;
    // Own-restore suppression is payload-based (not timeless bools): the text
    // poll consumes only its own payload, the image poll only its own hash.
    // A shared/timeless flag wedged after an image restore and swallowed the
    // next real user copy (CLIP-2 review, critical #1).
    private string? _ownText;
    private string? _ownImageHash;
    private uint _lastClipboardSequence;
    private bool _textSuppressedForSequence;
    private DateTimeOffset _lastCpuAlert = DateTimeOffset.MinValue;
    private int _lastArtHash;

    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _imageClipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    private readonly DispatcherTimer _collapseTimer = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private readonly DispatcherTimer _notificationTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    private readonly DispatcherTimer _fullscreenTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _pomoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private PomodoroTimer _pomodoro = null!; // created from settings in ctor (WRK-2)
    private PomodoroStats _pomodoroStats = null!; // created from settings in ctor (WRK-3)
    private readonly DispatcherTimer _mediaTickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private MediaService.MediaState? _lastMediaState; // MED-4: last applied state, re-projected each tick
    private DateTimeOffset _pomoLastTick = DateTimeOffset.Now;

    /// <summary>Raised so the tray menu checkboxes can mirror island state.</summary>
    public event Action<bool, bool>? TrayMenuStateChanged;

    public MainWindow()
    {
        // Load settings BEFORE InitializeComponent and suppress slider/check handlers
        // while XAML loads: BAML sets slider values (coerced to their minimums), which
        // would otherwise fire ValueChanged and overwrite the file with init artifacts.
        _settings = _settingsStore.Load();
        _devService = new DevProjectService(() => _settings.DevProjectPath);
        _loadingSettings = true;
        InitializeComponent();
        _loadingSettings = false;
        _registry.Register(_systemModule);
        _registry.Register(_mediaModule);
        _registry.Register(_clipboardModule);
        _registry.Register(_launcherModule);
        _registry.Register(_notificationsModule);

        if (_clipboardModule.History.PruneOlderThan(DateTimeOffset.Now, _settings.ClipboardRetentionDaysCount) > 0)
        {
            _clipboardModule.Save(); // persist pruning immediately (migration already saved in Load)
        }

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;

        _clockTimer.Tick += OnClockTick;
        _mediaTickTimer.Tick += OnMediaTick;
        _pomoTimer.Tick += OnPomoTick;
        _pomodoro = CreatePomodoroFromSettings();
        _pomodoro.PhaseCompleted += NotifyPomoPhaseCompleted;
        _pomodoroStats = new PomodoroStats(_settings.PomodoroTotalWorkSessions, _settings.PomodoroTotalFocusMinutes);
        _clipboardTimer.Tick += OnClipboardTick;
        _clipboardTimer.Interval = TimeSpan.FromMilliseconds(900);
        _imageClipboardTimer.Tick += OnImageClipboardTick;
        _imageClipboardTimer.Interval = TimeSpan.FromMilliseconds(2500);
        _collapseTimer.Tick += (_, _) => { if (_state is IslandState.Hover or IslandState.Expanded) SetState(_settings.FocusMode ? IslandState.Focus : IslandState.Idle); };
        _notificationTimer.Tick += (_, _) => { if (_state == IslandState.Notification) SetState(_stateBeforeNotification); };
        _fullscreenTimer.Tick += OnFullscreenTick;

        SystemEventsPowerSubscribe();
    }

    // ---------------------------------------------------------------- lifecycle

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var source = PresentationSource.FromVisual(this) as HwndSource;
        if (source is not null)
        {
            source.AddHook(WndProcHook);
            _failedHotkeys = Win32.RegisterGlobalHotKeys(source.Handle);
            if (_failedHotkeys.Count > 0)
            {
                FileLogger.Write($"hotkeys busy (taken by another app?): {string.Join(", ", _failedHotkeys)}");
            }
        }

        Win32.ApplyIslandStyle(this);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        ApplyTheme();
        Reposition(animate: false);
        LoadSettingsIntoUi();
        ApplyPageTabVisibility();
        ShowPage(_currentPage);
        RefreshClipboardUi();
        RefreshNotificationUi();
        UpdateClock();

        if (_settings.FocusMode)
        {
            SetState(IslandState.Focus, animate: false);
        }

        _clockTimer.Start();
        _clipboardTimer.Start();
        _imageClipboardTimer.Start();
        _fullscreenTimer.Start();
        // AUTO-2 review (pre-existing GAM-1 lag): evaluate once now so a
        // fullscreen app already running at launch does not leave
        // _fullscreenActive stale-false (and effective DND wrong) for the
        // first 2s tick.
        OnFullscreenTick(null, EventArgs.Empty);

        _mediaModule.Service.Changed += (_, _) => Dispatcher.InvokeAsync(RefreshMediaAsync);
        _ = RefreshMediaAsync();

        _notificationsModule.Items.AddRange(Db.LoadNotifications());
        InitAiConversation();
        RefreshPomoPresetChips();
        RefreshPomoUi();
        PushNotification("Nexus Island", "Остров активен. Ctrl+Alt+Space — панель, Ctrl+Alt+N — скрыть/показать.", NotificationPriority.Low, persist: false);

        _isolatedHost.ModuleReady += record => Dispatcher.InvokeAsync(() =>
        {
            PushNotification($"Модуль {record.Manifest.Name} готов", "Изолированный модуль запущен в отдельном процессе.", NotificationPriority.Low);
            UpdateSettingsMeta();
            RefreshIsolatedModulesUi();
        });
        _isolatedHost.ModuleFailed += record => Dispatcher.InvokeAsync(() =>
        {
            PushNotification($"Модуль {record.Manifest.Name} недоступен", record.LastError ?? "неизвестная ошибка", NotificationPriority.High);
            UpdateSettingsMeta();
            RefreshIsolatedModulesUi();
        });
        _ = _isolatedHost.StartAllAsync(_settings.DisabledIsolatedModules);
        RefreshIsolatedModulesUi();

        // UPD-2: silent cadence check (announce-only; never downloads).
        _ = RunAutoUpdateCheckAsync();

        // Only now is the new build "verified": everything above (timers, media,
        // DB, isolated host) survived a full load. A crash anywhere earlier
        // leaves the pending marker armed for StartupGuard to roll back.
        _updateService.MarkVerified();
    }

    public void ShutdownCleanly()
    {
        _clockTimer.Stop();
        _clipboardTimer.Stop();
        _imageClipboardTimer.Stop();
        _fullscreenTimer.Stop();
        _pomoTimer.Stop();
        _mediaTickTimer.Stop();
        _collapseTimer.Stop();
        _notificationTimer.Stop();

        var source = PresentationSource.FromVisual(this) as HwndSource;
        if (source is not null)
        {
            Win32.UnregisterGlobalHotKeys(source.Handle);
            source.RemoveHook(WndProcHook);
        }

        try
        {
            _settingsStore.Save(_settings);
            _clipboardModule.Save();
        }
        finally
        {
            // Stop isolated children even if a save above throws (review #6);
            // hung runners would otherwise orphan.
            _isolatedHost.StopAll();
        }

        _registry.ShutdownAll();
        SystemEventsPowerUnsubscribe();
    }

    // ---------------------------------------------------------------- state machine

    public void SetState(IslandState state, bool animate = true)
    {
        if (state == IslandState.Hidden)
        {
            _mediaTickTimer.Stop(); // MED-4 review: early return must not skip the stop
            _state = IslandState.Hidden;
            Hide();
            return;
        }

        if (_state == IslandState.Hidden && !IsVisible)
        {
            Show();
            Win32.ApplyIslandStyle(this);
        }

        _stateBeforeNotification = _state == IslandState.Notification ? _stateBeforeNotification : _state;
        _state = state;

        IdlePanel.Visibility = state is IslandState.Idle or IslandState.Focus ? Visibility.Visible : Visibility.Collapsed;
        HoverPanel.Visibility = state == IslandState.Hover ? Visibility.Visible : Visibility.Collapsed;
        NotificationPanel.Visibility = state == IslandState.Notification ? Visibility.Visible : Visibility.Collapsed;
        ExpandedPanel.Visibility = state == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        if (state == IslandState.Focus)
        {
            // Focus keeps only the clock: hide media text, cpu chip and the music glyph.
            IdleMediaText.Visibility = Visibility.Collapsed;
            if (IdlePanel.Children.Count > 3) IdlePanel.Children[3].Visibility = Visibility.Collapsed;
            if (IdlePanel.Children.Count > 0) IdlePanel.Children[0].Visibility = Visibility.Collapsed;
        }
        else
        {
            IdleMediaText.Visibility = Visibility.Visible;
            if (IdlePanel.Children.Count > 3) IdlePanel.Children[3].Visibility = Visibility.Visible;
            if (IdlePanel.Children.Count > 0) IdlePanel.Children[0].Visibility = Visibility.Visible;
        }

        AnimateToSize(state, animate);
        // PLACEMENT-1 review: transitions INTO or OUT OF Expanded pin to the
        // current monitor — entering must not teleport mid-expansion, and
        // leaving must not teleport either: the next 1s tick's
        // EvaluateFollowMonitor glides the (by then collapsed) pill instead.
        bool expandedTransition = state == IslandState.Expanded
            || _stateBeforeNotification == IslandState.Expanded;
        Reposition(animate: false, useCurrentSize: true, suppressMonitorFollow: expandedTransition);

        if (state == IslandState.Expanded)
        {
            _ = RefreshDevUiAsync();
            RefreshMediaAsync();
            RefreshSystemUi(_systemModule.Monitor.Sample());
            RefreshVolumeUi();
            RefreshLauncherUi(SearchBox.Text);
            RefreshClipboardUi();
            // NOTIF-4: landing expanded on the center page marks it read —
            // also covers re-expanding after a collapse (no ShowPage call).
            // NOTIF-8 review: same per-visit reset for the text query here.
            if (_currentPage == "NotificationsCard")
            {
                _unreadNotifications = 0;
                RefreshNotificationBadge();
                if (!string.IsNullOrEmpty(NotificationFilterBox?.Text))
                {
                    NotificationFilterBox.Text = string.Empty; // TextChanged refreshes; harmless double below
                }
            }

            RefreshNotificationUi();
            _mediaTickTimer.Start(); // MED-4: live position while expanded
        }

        if (state == IslandState.Notification)
        {
            _notificationTimer.Stop();
            _notificationTimer.Start();
        }
        else
        {
            _notificationTimer.Stop();
        }

        if (state != IslandState.Expanded)
        {
            _mediaTickTimer.Stop(); // MED-4: no idle wakeups while collapsed
            SetKeyboardInteractive(false);
        }
    }

    // Second-launch signal (App's named event): launching the exe again means
    // "open the island" — show it if hidden, expand if collapsed, and never
    // collapse an already-expanded island.
    public void ShowFromSecondLaunch()
    {
        if (_state == IslandState.Hidden || _hiddenByFullscreen)
        {
            ToggleExpanded();
        }
        else if (_state != IslandState.Expanded)
        {
            SetState(IslandState.Expanded);
        }
    }

    public void ToggleExpanded()
    {
        if (_state == IslandState.Hidden || _hiddenByFullscreen)
        {
            _hiddenByFullscreen = false;
            SetState(_settings.FocusMode ? IslandState.Focus : IslandState.Idle);
            return;
        }

        SetState(_state == IslandState.Expanded ? (_settings.FocusMode ? IslandState.Focus : IslandState.Idle) : IslandState.Expanded);
    }

    private void AnimateToSize(IslandState state, bool animate)
    {
        var size = Sizes[state];
        double scale = _settings.Scale;
        double targetW = size.Width * scale;
        double targetH = size.Height * scale;

        if (!animate)
        {
            Width = targetW;
            Height = targetH;
            Shell.CornerRadius = new CornerRadius(size.Radius * scale);
            return;
        }

        var easing = state == IslandState.Expanded
            ? (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(state == IslandState.Expanded ? 360 : 280);

        BeginAnimation(WidthProperty, new DoubleAnimation(Width, targetW, duration) { EasingFunction = easing });
        BeginAnimation(HeightProperty, new DoubleAnimation(Height, targetH, duration) { EasingFunction = easing });
        // Corner radius follows the size instantly; animating it adds visual noise at these durations.
        Shell.CornerRadius = new CornerRadius(size.Radius * scale);

        // Gentle content crossfade so panel swaps don't pop.
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(180)));
    }

    /// <summary>Anchors the island to the top-center of the configured monitor.</summary>
    /// <param name="preferredIndex">PLACEMENT-1 review: caller already probed
    /// (evaluate path) — position exactly there instead of re-probing.</param>
    /// <param name="suppressMonitorFollow">PLACEMENT-1 review: pin to the
    /// current monitor without probing (entering Expanded must not move the
    /// panel mid-animation; the next tick/collapse handles the change).</param>
    private void Reposition(bool animate, bool useCurrentSize = false, int? preferredIndex = null, bool suppressMonitorFollow = false)
    {
        try
        {
            var monitors = MonitorPlacement.GetMonitors(this);
            if (monitors.Count == 0) return;
            int index = suppressMonitorFollow && _effectiveMonitorIndex >= 0
                ? Math.Clamp(_effectiveMonitorIndex, 0, monitors.Count - 1)
                : preferredIndex is { } preferred
                    ? Math.Clamp(preferred, 0, monitors.Count - 1)
                    : EffectiveMonitorIndex(monitors.Count);
            _effectiveMonitorIndex = index;
            var work = monitors[index].DipWorkArea;

            double w = useCurrentSize ? Width : Sizes[_state].Width * _settings.Scale;
            double h = useCurrentSize ? Height : Sizes[_state].Height * _settings.Scale;
            double targetLeft = MonitorPlacement.CenterX(work) - w / 2;
            double targetTop = MonitorPlacement.TopY(work, _settings.TopOffset);

            if (animate && IsLoaded)
            {
                var duration = TimeSpan.FromMilliseconds(240);
                var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
                BeginAnimation(LeftProperty, new DoubleAnimation(Left, targetLeft, duration) { EasingFunction = easing });
                BeginAnimation(TopProperty, new DoubleAnimation(Top, targetTop, duration) { EasingFunction = easing });
            }
            else
            {
                Left = targetLeft;
                Top = targetTop;
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"reposition failed: {ex.Message}");
        }
    }

    /// <summary>PLACEMENT-1: effective monitor = Core policy over the live
    /// probes (foreground window, cursor) and the manual setting. Probes run
    /// only when follow is on; the island's own foreground window is ignored
    /// (its monitor would pin the island wherever it already sits).</summary>
    private int EffectiveMonitorIndex(int monitorCount)
    {
        int? foreground = null;
        int? cursor = null;
        if (_settings.FollowActiveMonitor && monitorCount > 1)
        {
            IntPtr fgHwnd = ForegroundApp.GetForegroundWindowHandle();
            if (fgHwnd != IntPtr.Zero)
            {
                try
                {
                    var helper = new System.Windows.Interop.WindowInteropHelper(this);
                    if (fgHwnd != helper.Handle)
                    {
                        foreground = MonitorPlacement.IndexForWindow(fgHwnd);
                    }
                }
                catch
                {
                    // Probe is advisory — fall through to cursor/manual.
                }
            }

            cursor = MonitorPlacement.IndexForCursor();
        }

        return ActiveMonitorPolicy.Pick(
            monitorCount, _settings.MonitorIndex, foreground, cursor, _settings.FollowActiveMonitor);
    }

    /// <summary>PLACEMENT-1 review: index for DISPLAYING where the island
    /// sits — the last recorded physical monitor when known (honest while
    /// Expanded/Hidden, where the probe result is only a future target),
    /// else a fresh probe.</summary>
    private int DisplayMonitorIndex(int monitorCount)
    {
        if (_effectiveMonitorIndex >= 0)
        {
            return Math.Clamp(_effectiveMonitorIndex, 0, Math.Max(0, monitorCount - 1));
        }

        return EffectiveMonitorIndex(Math.Max(1, monitorCount));
    }

    /// <summary>PLACEMENT-1: on the 1s tick, glide to the active monitor when
    /// follow is on and the effective monitor changed. Never while Expanded
    /// (the panel must not slide from under the reader) or Hidden.</summary>
    private void EvaluateFollowMonitor()
    {
        if (!_settings.FollowActiveMonitor
            || _state is IslandState.Hidden or IslandState.Expanded)
        {
            return;
        }

        try
        {
            var monitors = MonitorPlacement.GetMonitors(this);
            if (monitors.Count <= 1) return;
            int effective = EffectiveMonitorIndex(monitors.Count);
            if (_effectiveMonitorIndex < 0)
            {
                _effectiveMonitorIndex = effective; // failure-recovery learn (see field note)
                return;
            }

            if (effective != _effectiveMonitorIndex)
            {
                FileLogger.Write($"follow-monitor: { _effectiveMonitorIndex} -> {effective} (state={_state})");
                // preferredIndex: position exactly where we evaluated (no
                // second probe that could disagree in the same tick — review).
                Reposition(animate: true, useCurrentSize: true, preferredIndex: effective);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"follow-monitor evaluate failed: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- mouse / hotkeys

    private void Root_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        if (_state == IslandState.Idle && !_settings.FocusMode)
        {
            SetState(IslandState.Hover);
        }
    }

    private void Root_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_state is IslandState.Hover or IslandState.Expanded)
        {
            _collapseTimer.Start();
        }
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state is IslandState.Idle or IslandState.Hover or IslandState.Focus)
        {
            SetState(IslandState.Expanded);
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == Win32.HOTKEY_TOGGLE)
            {
                if (_state == IslandState.Hidden) SetState(_settings.FocusMode ? IslandState.Focus : IslandState.Idle);
                else SetState(IslandState.Hidden);
                handled = true;
            }
            else if (id == Win32.HOTKEY_EXPAND)
            {
                ToggleExpanded();
                if (_state == IslandState.Expanded)
                {
                    SetKeyboardInteractive(true);
                    ShowPage("LauncherCard");
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                }
                handled = true;
            }
            else if (id == Win32.HOTKEY_HIDE)
            {
                SetState(IslandState.Hidden);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// The island normally never takes keyboard focus (WS_EX_NOACTIVATE).
    /// While typing in the launcher search we temporarily allow activation,
    /// then restore the no-activate style on collapse.
    /// </summary>
    private void SetKeyboardInteractive(bool enabled)
    {
        var source = PresentationSource.FromVisual(this) as HwndSource;
        IntPtr hwnd = source?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;

        int style = NativeMethods.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        if (enabled)
        {
            NativeMethods.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, style & ~Win32.WS_EX_NOACTIVATE);
            Activate();
        }
        else
        {
            NativeMethods.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, style | Win32.WS_EX_NOACTIVATE);
        }
    }

    private void SearchBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetKeyboardInteractive(true);
    }

    // Same activation as the search box: the island is NOACTIVATE until a text
    // input is clicked, otherwise keystrokes would never reach the AI fields.
    private void AiInput_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        SetKeyboardInteractive(true);
    }

    // ---------------------------------------------------------------- expanded pages (sub-islands)
    // The expanded panel is a set of pages shown one at a time instead of one
    // long scrolling stack: tabs on top, exactly one page visible below.

    // CUST-2 review: single source of truth — derive from Core PageTabs.All
    // so the shell list can never drift from the visibility catalog. The
    // remaining pair (All vs XAML tab Tags) fails visibly, not silently.
    private static readonly string[] PageNames = PageTabs.All;

    private string _currentPage = "PageHome";

    private void PageNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page })
        {
            ShowPage(page);
        }
    }

    private void ShowPage(string page)
    {
        // CUST-2: a hidden page's tab is collapsed, so it cannot be shown
        // either — programmatic callers (hotkeys) land on Home instead.
        if (!PageNames.Contains(page) || !PageTabs.IsVisible(page, _settings.HiddenPageNames))
        {
            page = "PageHome";
        }

        _currentPage = page;

        // NOTIF-4: viewing the center marks everything read.
        // NOTIF-8 review: the text query is a per-visit view (like the
        // NOTIF-5 "opens on all" contract) — a stale typed query must not
        // invisibly filter the next visit. Clearing the box fires
        // TextChanged → pagination reset + refresh for free.
        if (page == "NotificationsCard")
        {
            _unreadNotifications = 0;
            RefreshNotificationBadge();
            if (!string.IsNullOrEmpty(NotificationFilterBox?.Text))
            {
                NotificationFilterBox.Text = string.Empty;
            }
        }

        // UPD-3: the stamp may have changed (silent check) since last show.
        if (page == "UpdatesCard")
        {
            RefreshUpdLastCheckLine();
        }

        foreach (string name in PageNames)
        {
            if (FindName(name) is FrameworkElement element)
            {
                element.Visibility = name == page ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        foreach (Button button in PageNavPanel.Children.OfType<Button>())
        {
            SetThemeButtonState(button, button.Tag as string == page);
        }
    }

    // CUST-2: optional-page visibility chips in Settings. A chip is ENACTED
    // (accent + semibold, like the DND presets) when its tab is SHOWN.
    // Required pages (Home/Settings) get no chip — they cannot be hidden.
    private static readonly Dictionary<string, string> PageTabLabels = new()
    {
        ["DevCard"] = "Разработка",
        ["AiCard"] = "AI",
        ["LauncherCard"] = "Поиск",
        ["ClipboardCard"] = "Буфер",
        ["NotificationsCard"] = "Уведомл.",
        ["UpdatesCard"] = "Обновления",
        ["FocusCard"] = "Фокус",
    };

    private void RefreshPageTabChips()
    {
        PageTabsPanel.Children.Clear();
        var style = TryFindResource("IconButton") as Style;
        var accent = TryFindResource("AccentBrush") as Brush;
        foreach (string page in PageTabs.All)
        {
            if (PageTabs.Required.Contains(page))
            {
                continue;
            }

            bool visible = PageTabs.IsVisible(page, _settings.HiddenPageNames);
            var chip = new Button
            {
                Content = PageTabLabels.TryGetValue(page, out string? label) ? label : page,
                Tag = page,
                Style = style,
                Width = double.NaN,
                MinWidth = 58,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 6),
            };
            if (visible)
            {
                chip.FontWeight = FontWeights.SemiBold;
                if (accent is not null)
                {
                    chip.Foreground = accent;
                }
            }

            chip.ToolTip = visible ? "Вкладка показана — нажмите, чтобы скрыть" : "Вкладка скрыта — нажмите, чтобы показать";
            chip.Click += PageTabChip_Click;
            PageTabsPanel.Children.Add(chip);
        }
    }

    private void PageTabChip_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || sender is not Button { Tag: string page })
        {
            return;
        }

        bool currentlyVisible = PageTabs.IsVisible(page, _settings.HiddenPageNames);
        _settings.HiddenPageNames = PageTabs.WithVisibility(_settings.HiddenPageNames, page, visible: !currentlyVisible);
        SaveSettings();
        RefreshPageTabChips();
        ApplyPageTabVisibility();
    }

    /// <summary>CUST-2: collapses nav buttons of hidden pages; if the
    /// current page just became hidden, falls back to Home (always visible).</summary>
    private void ApplyPageTabVisibility()
    {
        foreach (Button button in PageNavPanel.Children.OfType<Button>())
        {
            if (button.Tag is string page)
            {
                button.Visibility = PageTabs.IsVisible(page, _settings.HiddenPageNames)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        if (!PageTabs.IsVisible(_currentPage, _settings.HiddenPageNames))
        {
            ShowPage("PageHome");
        }
    }

    private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Wheel events over a no-activate window go to the window below; forward scrolling locally.
        if (sender is ScrollViewer viewer && viewer.ScrollableHeight > 0)
        {
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta / 120.0 * 24);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- focus timer (WRK-1)

    private void PomoStartPause_Click(object sender, RoutedEventArgs e)
    {
        if (_pomodoro.IsRunning)
        {
            _pomodoro.Pause();
            _pomoTimer.Stop();
        }
        else
        {
            _pomodoro.Start();
            _pomoLastTick = DateTimeOffset.Now;
            _pomoTimer.Start();
        }

        RefreshPomoUi();
    }

    private void PomoSkip_Click(object sender, RoutedEventArgs e)
    {
        _pomodoro.Skip();
        RefreshPomoUi();
    }

    private void PomoReset_Click(object sender, RoutedEventArgs e)
    {
        _pomodoro.Reset();
        _pomoTimer.Stop();
        RefreshPomoUi();
    }

    // A11Y-2: keyboard control of the Pomodoro timer on the Focus page.
    // The island is WS_EX_NOACTIVATE by default — SetKeyboardInteractive(true)
    // on the card press gives it a focused surface (same mechanism as the
    // search box); collapse restores the no-activate style as everywhere.
    private void FocusCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        SetKeyboardInteractive(true);
        FocusCard.Focus();
    }

    private void FocusCard_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_loadingSettings) return;
        // Modified chords (Ctrl+Space etc.) and text-editing keys stay default.
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        // Review: only when the CARD itself holds focus — Space on a focused
        // child button (preset chip / Сброс / Пропустить) must keep standard
        // button activation instead of toggling the timer from tunnel phase.
        if (!ReferenceEquals(Keyboard.FocusedElement, FocusCard)) return;
        // Review: held-key auto-repeat must not toggle repeatedly.
        if (e.IsRepeat) return;

        if (e.Key == Key.Space || e.Key == Key.P)
        {
            PomoStartPause_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.R)
        {
            PomoReset_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnPomoTick(object? sender, EventArgs e)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        TimeSpan elapsed = now - _pomoLastTick;
        _pomoLastTick = now;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero; // wall clock stepped backwards (NTP/manual): no-op tick, Tick would throw
        }

        if (elapsed > TimeSpan.FromMinutes(1))
        {
            elapsed = TimeSpan.FromMinutes(1); // suspend/resume guard: no giant jumps
        }

        _pomodoro.Tick(elapsed); // PhaseCompleted -> NotifyPomoPhaseCompleted (subscribed in ctor)
        RefreshPomoUi();
    }

    private void NotifyPomoPhaseCompleted(PomodoroPhase finished)
    {
        // WRK-3: only a naturally completed work phase is recorded —
        // Skip() never raises PhaseCompleted, and breaks don't add focus.
        if (finished == PomodoroPhase.Work)
        {
            _pomodoroStats.RecordCompletedWorkSession(_pomodoro.WorkDuration);
            _settings.PomodoroTotalWorkSessions = _pomodoroStats.TotalWorkSessions;
            _settings.PomodoroTotalFocusMinutes = _pomodoroStats.TotalFocusMinutes;
            SaveSettings();
            RefreshPomoUi();
        }

        string text = finished == PomodoroPhase.Work
            ? "Рабочая сессия завершена — перерыв."
            : "Перерыв окончен — за работу.";
        PushNotification("Фокус · Помодоро", text, NotificationPriority.Normal);
    }

    // WRK-2 duration presets: (name, work min, short break min, long break min).
    private static readonly (string Name, int Work, int Short, int Long)[] PomoPresets =
    {
        ("25/5", 25, 5, 15),
        ("50/10", 50, 10, 30),
        ("15/5", 15, 5, 15),
        ("90/15", 90, 15, 45),
    };

    private PomodoroTimer CreatePomodoroFromSettings() => new(
        work: TimeSpan.FromMinutes(_settings.PomodoroWorkMinutes),
        shortBreak: TimeSpan.FromMinutes(_settings.PomodoroShortBreakMinutes),
        longBreak: TimeSpan.FromMinutes(_settings.PomodoroLongBreakMinutes));

    private void PomoPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: (int work, int shortBreak, int longBreak) })
        {
            return;
        }

        _settings.PomodoroWorkMinutes = work;
        _settings.PomodoroShortBreakMinutes = shortBreak;
        _settings.PomodoroLongBreakMinutes = longBreak;
        SaveSettings();

        // Durations live in the timer instance: recreate it (paused, fresh
        // work phase) instead of disturbing a running countdown.
        _pomoTimer.Stop();
        _pomodoro.PhaseCompleted -= NotifyPomoPhaseCompleted;
        _pomodoro = CreatePomodoroFromSettings();
        _pomodoro.PhaseCompleted += NotifyPomoPhaseCompleted;
        RefreshPomoPresetChips();
        RefreshPomoUi();
    }

    // WRK-4: guards slider sync so programmatic Value sets (preset clicks,
    // settings import) don't re-apply derived breaks over the chosen preset.
    private bool _syncingPomoSlider;

    // WRK-4: custom work length; breaks derive from it (Core PomodoroDurations).
    // Like presets, applying recreates the timer paused at a fresh work phase.
    private void PomoCustomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || _syncingPomoSlider)
        {
            return;
        }

        int work = (int)Math.Round(e.NewValue);
        var durations = PomodoroDurations.DeriveBreaks(work);
        _settings.PomodoroWorkMinutes = durations.Work;
        _settings.PomodoroShortBreakMinutes = durations.ShortBreak;
        _settings.PomodoroLongBreakMinutes = durations.LongBreak;
        SaveSettings();

        _pomoTimer.Stop();
        _pomodoro.PhaseCompleted -= NotifyPomoPhaseCompleted;
        _pomodoro = CreatePomodoroFromSettings();
        _pomodoro.PhaseCompleted += NotifyPomoPhaseCompleted;
        RefreshPomoPresetChips();
        RefreshPomoUi();
    }

    private void RefreshPomoPresetChips()
    {
        PomoPresetPanel.Children.Clear();
        var style = TryFindResource("IconButton") as Style;
        var accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush;
        foreach (var preset in PomoPresets)
        {
            var chip = new Button
            {
                Content = preset.Name,
                Tag = (preset.Work, preset.Short, preset.Long),
                Style = style,
                Width = double.NaN,
                MinWidth = 58,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 4),
            };
            bool active = preset.Work == _settings.PomodoroWorkMinutes
                && preset.Short == _settings.PomodoroShortBreakMinutes
                && preset.Long == _settings.PomodoroLongBreakMinutes;
            if (active)
            {
                chip.FontWeight = FontWeights.SemiBold;
                if (accent is not null)
                {
                    chip.Foreground = accent;
                }
            }

            chip.Click += PomoPreset_Click;
            PomoPresetPanel.Children.Add(chip);
        }

        // WRK-4: keep the custom slider/label in step with the persisted triple.
        // Note: slider range is 5..90; an imported exotic value (<5 or >90) shows
        // clamped on the thumb while the label stays truthful — next drag fixes it.
        _syncingPomoSlider = true;
        try
        {
            PomoCustomSlider.Value = _settings.PomodoroWorkMinutes;
            PomoCustomLabel.Text = $"Своя длительность работы: {_settings.PomodoroWorkMinutes} мин";
        }
        finally
        {
            _syncingPomoSlider = false;
        }
    }

    private void RefreshPomoUi()
    {
        PomoPhase.Text = _pomodoro.Phase switch
        {
            PomodoroPhase.Work => "Работа",
            PomodoroPhase.ShortBreak => "Перерыв",
            _ => "Длинный перерыв",
        };
        TimeSpan remaining = _pomodoro.Remaining;
        PomoTime.Text = $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}";
        PomoProgress.Value = _pomodoro.PhaseProgress * 100;
        PomoStatus.Text = $"Сессии: {_pomodoro.CompletedWorkSessions} · {(int)_pomodoro.WorkDuration.TotalMinutes} мин работа / {(int)_pomodoro.ShortBreakDuration.TotalMinutes} мин перерыв";
        // WRK-3: all-time line (hidden until the first recorded session).
        string totalLine = _pomodoroStats.FormatSummaryLine();
        PomoTotal.Text = totalLine;
        PomoTotal.Visibility = totalLine.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PomoStartButton.Content = _pomodoro.IsRunning ? "Пауза" : "Старт";
    }

    // ---------------------------------------------------------------- timers

    // Scheduled Do-Not-Disturb (AUTO-1): effective DND = manual toggle OR the
    // active schedule window. The manual setting and tray checkbox keep their
    // own meaning; the schedule only ever adds silence.
    private bool _dndBySchedule;
    private bool _fullscreenActive;
    private string _gamingLabel = string.Empty;

    // GAM-2: when the current fullscreen streak started, and the last
    // rendered gaming line so 2s ticks only touch the label on change.
    private DateTimeOffset? _fullscreenSince;
    private string _lastGamingText = string.Empty;
    private string _lastActiveLabel = string.Empty;

    // AUTO-2: effective DND = manual toggle OR schedule window OR (when the
    // setting is on) a running fullscreen app. Only the popup is gated;
    // notifications still persist (see PushNotification).
    private bool EffectiveDoNotDisturb =>
        _settings.DoNotDisturb || _dndBySchedule
        || (_settings.DndDuringFullscreen && _fullscreenActive);

    private void EvaluateDndSchedule()
    {
        DateTime now = DateTime.Now;
        bool active = _settings.DndScheduleEnabled
            && DndSchedule.IsActive(now.Hour * 60 + now.Minute, _settings.DndStartMinutes, _settings.DndEndMinutes);
        if (active == _dndBySchedule)
        {
            return;
        }

        _dndBySchedule = active;
        FileLogger.Write($"dnd schedule {(active ? "on" : "off")} ({DndSchedule.Format(_settings.DndStartMinutes)}-{DndSchedule.Format(_settings.DndEndMinutes)})");
        UpdateDndIcon();
    }

    private void OnClockTick(object? sender, EventArgs e)
    {
        EvaluateDndSchedule();
        EvaluateFollowMonitor();
        UpdateClock();
        if (_state == IslandState.Hidden) return;

        // PER-1/GAM-1: "Активно" line on the Home page — process name only,
        // 1s cadence. While a fullscreen app is detected OnFullscreenTick owns
        // the line ("В игре: …"), so the regular label must not overwrite it.
        // Mode is tracked by _fullscreenActive, never by label emptiness.
        if (!_fullscreenActive)
        {
            string foregroundLabel = ForegroundLabel.Format(
                ForegroundApp.GetCurrentProcessName(Environment.ProcessId));
            if (foregroundLabel.Length > 0 && foregroundLabel != _lastActiveLabel)
            {
                _lastActiveLabel = foregroundLabel;
                ForegroundText.Text = $"Активно: {foregroundLabel}";
            }
        }

        var snapshot = _systemModule.Monitor.Sample();
        UpdateIdleAndHover(snapshot);
        if (_state == IslandState.Expanded)
        {
            RefreshSystemUi(snapshot);
            _ = RefreshMediaAsync();
        }
    }

    private uint _lastTextSequence;

    private void OnClipboardTick(object? sender, EventArgs e)
    {
        if (!_settings.ClipboardHistoryEnabled || _state == IslandState.Hidden) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            string? text = Clipboard.GetText();
            uint sequence = ClipboardSequence.Get();
            if (_ownText is not null && text != _ownText)
            {
                _ownText = null; // stale token: the user copied something else first
            }

            if (_ownText is not null && text == _ownText)
            {
                _ownText = null; // consumed by this poll only
                _lastTextSequence = sequence; // the next tick must not re-add our own restore
                return;
            }

            // Sequence gate (CLIP-3 review): unchanged clipboard content must
            // not re-Add every 900 ms — Add returns Moved for existing text,
            // which used to Save/rebuild the list and wipe the user's filter
            // mid-typing. A genuine re-copy increments the sequence and passes.
            if (sequence != 0 && sequence == _lastTextSequence)
            {
                return;
            }

            _lastTextSequence = sequence;

            // One clipboard sequence carrying both formats = one copy: if the
            // image poll already captured this sequence, skip the text twin.
            if (_textSuppressedForSequence && sequence == _lastClipboardSequence)
            {
                return;
            }

            if (_clipboardModule.History.Add(text) is ClipboardAddResult.Added or ClipboardAddResult.Moved)
            {
                _clipboardModule.Save();
                if (_state == IslandState.Expanded)
                {
                    // Clearing a set filter refreshes via TextChanged already.
                    if (!ResetClipboardFilterIfSet())
                    {
                        RefreshClipboardUi();
                    }
                }
            }
        }
        catch
        {
            // Clipboard can be temporarily unavailable (lock screen, busy app) — retry next tick.
        }
    }

    private string? _lastImageHash;

    /// <summary>
    /// Image poll gated by the clipboard sequence number: unchanged clipboard
    /// content costs one P/Invoke per tick, never a PNG re-encode (review #2).
    /// Own restores are suppressed by payload hash, consumed only here.
    /// </summary>
    private void OnImageClipboardTick(object? sender, EventArgs e)
    {
        if (!_settings.ClipboardHistoryEnabled || _state == IslandState.Hidden) return;
        try
        {
            uint sequence = ClipboardSequence.Get();
            if (sequence == _lastClipboardSequence) return; // unchanged: no decode, no encode
            _lastClipboardSequence = sequence;

            if (!Clipboard.ContainsImage()) return;
            var image = Clipboard.GetImage();
            if (image is null) return;

            // Dimension guard BEFORE the expensive PNG encode.
            long megapixels = (long)image.PixelWidth * image.PixelHeight / 1_000_000L;
            if (megapixels > 12)
            {
                FileLogger.Write($"clipboard image skipped: {image.PixelWidth}x{image.PixelHeight} too large");
                _textSuppressedForSequence = false;
                return;
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] png = ms.ToArray();
            if (png.Length > ClipboardHistory.MaxImageBytes)
            {
                FileLogger.Write($"clipboard image skipped: {png.Length} bytes over limit");
                _textSuppressedForSequence = false;
                return;
            }

            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
            if (_ownImageHash is not null)
            {
                bool isOurs = hash == _ownImageHash;
                _ownImageHash = null; // consumed by this poll either way (CLIP-7 review)
                if (isOurs)
                {
                    return;
                }
                // Not ours: fall through — a stale token must never eat a
                // later manual copy of identical pixels (the text poll
                // clears its token on mismatch the same way).
            }

            if (hash == _lastImageHash) return;
            _lastImageHash = hash;
            _textSuppressedForSequence = true; // suppress the text twin of this copy

            if (_clipboardModule.History.AddImage(png, hash) is ClipboardAddResult.Added or ClipboardAddResult.Moved)
            {
                _clipboardModule.Save();
                if (_state == IslandState.Expanded)
                {
                    if (!ResetClipboardFilterIfSet())
                    {
                        RefreshClipboardUi();
                    }
                }
            }
        }
        catch
        {
            // Same transient-clipboard tolerance as the text poll.
        }
    }

    private void OnFullscreenTick(object? sender, EventArgs e)
    {
        bool fullscreen = Win32.IsFullscreenAppRunning();

        // GAM-1: the Home page shows which app is currently fullscreen
        // ("В игре: …"), even when the island stays visible because
        // HideOnFullscreen is off. Process name only — no window titles.
        // Mode lives in _fullscreenActive; an unavailable foreground name
        // keeps the previous gaming text instead of clearing the mode.
        bool wasFullscreen = _fullscreenActive;
        _fullscreenActive = fullscreen;
        // AUTO-2: the bell icon reflects the fullscreen DND source too.
        if (fullscreen != wasFullscreen)
        {
            UpdateDndIcon();
        }

        if (fullscreen)
        {
            if (!wasFullscreen)
            {
                _fullscreenSince = DateTimeOffset.Now;
            }

            string gamingLabel = ForegroundLabel.Format(
                ForegroundApp.GetCurrentProcessName(Environment.ProcessId));
            if (gamingLabel.Length > 0 && gamingLabel != _gamingLabel)
            {
                // GAM-2 review: a different app taking over fullscreen
                // mid-streak starts its own session clock; the first label
                // learned keeps the streak start set above.
                if (_gamingLabel.Length > 0)
                {
                    _fullscreenSince = DateTimeOffset.Now;
                }

                _gamingLabel = gamingLabel;
            }

            if (_gamingLabel.Length > 0)
            {
                // GAM-2: append the session length ("В игре: X · 12 минут").
                // Rebuilt every tick from the stored label + start time so
                // an unavailable foreground name keeps the previous text.
                // Wall-clock based on purpose: suspend time counts toward
                // the session; a backward clock step just shows the bare
                // label again (FormatDuration returns "" for negatives).
                string duration = ForegroundLabel.FormatDuration(
                    _fullscreenSince is { } since ? DateTimeOffset.Now - since : TimeSpan.Zero);
                string text = duration.Length > 0
                    ? $"В игре: {_gamingLabel} · {duration}"
                    : $"В игре: {_gamingLabel}";
                if (text != _lastGamingText)
                {
                    _lastGamingText = text;
                    ForegroundText.Text = text;
                }
            }
        }
        else if (_gamingLabel.Length > 0 || wasFullscreen)
        {
            // GAM-3: session summary on exit — a Low-priority persisted
            // notification (lands in the center list, never pops up).
            // Fires only at/above the configured minimum and only when a
            // label was actually learned during the streak.
            if (_gamingLabel.Length > 0 && _fullscreenSince is { } since
                && _settings.GamingSessionSummaryMinutes > 0)
            {
                var span = DateTimeOffset.Now - since;
                if (span.TotalMinutes >= _settings.GamingSessionSummaryMinutes)
                {
                    string duration = ForegroundLabel.FormatDuration(span);
                    if (duration.Length > 0)
                    {
                        PushNotification("Игровая сессия завершена", $"{_gamingLabel} · {duration}",
                            NotificationPriority.Low, persist: true);
                    }
                }
            }

            _gamingLabel = string.Empty;
            _fullscreenSince = null;
            _lastGamingText = string.Empty;
            ForegroundText.Text = _lastActiveLabel.Length > 0
                ? $"Активно: {_lastActiveLabel}"
                : "Активно: —";
        }

        if (!_settings.HideOnFullscreen) return;
        if (fullscreen && !_hiddenByFullscreen && _state != IslandState.Hidden)
        {
            _hiddenByFullscreen = true;
            Hide();
        }
        else if (!fullscreen && _hiddenByFullscreen)
        {
            _hiddenByFullscreen = false;
            Show();
            Win32.ApplyIslandStyle(this);
            Reposition(animate: false);
        }
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        string time = now.ToString("HH:mm", CultureInfo.CurrentCulture);
        IdleClock.Text = time;
        HoverClock.Text = time;
        ExpandedClock.Text = $"{now:ddd, d MMM} · {time}";
    }

    private void UpdateIdleAndHover(SystemSnapshot snapshot)
    {
        string cpuText = $"CPU {snapshot.CpuPercent:0}%";
        IdleCpu.Text = cpuText;
        HoverCpu.Text = cpuText;
        HoverRam.Text = $"RAM {snapshot.MemoryPercent:0}%";
        HoverBattery.Text = snapshot.BatteryPercent is int b ? $"Battery {b}%" : "Battery —";

        if (_settings.CpuWarningThreshold > 0
            && snapshot.CpuPercent >= _settings.CpuWarningThreshold
            && DateTimeOffset.Now - _lastCpuAlert > TimeSpan.FromMinutes(5))
        {
            _lastCpuAlert = DateTimeOffset.Now;
            PushNotification("Высокая загрузка процессора", $"CPU {snapshot.CpuPercent:0}% — порог {_settings.CpuWarningThreshold:0}%.", NotificationPriority.High);
        }
    }

    // ---------------------------------------------------------------- system

    private void RefreshSystemUi(SystemSnapshot snapshot)
    {
        SysCpu.Text = $"{snapshot.CpuPercent:0}%";
        SysCpuBar.Value = snapshot.CpuPercent;

        SysRam.Text = snapshot.MemoryTotalBytes > 0
            ? $"{snapshot.MemoryPercent:0}% · {ByteFormatter.Format(snapshot.MemoryUsedBytes)}"
            : "—";
        // SYS-5: free/total detail line; empty (hidden) when total unknown.
        SysRamFree.Text = MemoryFormatter.FormatFree(snapshot.MemoryUsedBytes, snapshot.MemoryTotalBytes);
        SysRamBar.Value = snapshot.MemoryPercent;

        if (snapshot.GpuPercent is double gpu)
        {
            SysGpu.Text = $"{gpu:0}%";
            SysGpuBar.Value = gpu;
        }
        else
        {
            SysGpu.Text = "—";
            SysGpuBar.Value = 0;
        }

        // SYS-10/11: which adapter owns the busiest engine + its VRAM
        // (hidden until resolved; suffix omitted when unknown/shared-only).
        SysGpuAdapter.Text = GpuAdapterFormatter.FormatDetailLine(
            snapshot.GpuAdapterName, snapshot.GpuAdapterMemoryBytes);

        SysNetwork.Text = snapshot.NetworkDownMbpsLabel > 0 || snapshot.NetworkUpMbpsLabel > 0
            ? $"↓ {snapshot.NetworkDownMbpsLabel:0.0} · ↑ {snapshot.NetworkUpMbpsLabel:0.0} Mbps"
            : "—";
        // SYS-7: which adapter those rates come from (hidden until probed).
        SysNetworkAdapter.Text = NetworkAdapterFormatter.FormatDetailLine(snapshot.NetworkAdapterName);

        // SYS-4: append the runtime estimate only when the OS provided one.
        // SYS-8: stage suffix ("· заряжается" / "· критический заряд" / …)
        // when the charge level warrants a word; empty otherwise.
        string remainingText = BatteryFormatter.FormatRemaining(snapshot.BatteryRemaining);
        string stageText = BatteryStageFormatter.FormatStageSuffix(
            snapshot.BatteryPercent, snapshot.BatteryOnAcPower, snapshot.BatteryIsCharging);
        SysBattery.Text = snapshot.BatteryPercent is int bp
            ? $"Батарея: {bp}% ({snapshot.BatteryState})" + stageText + (remainingText.Length > 0 ? $" · {remainingText}" : string.Empty)
            : string.Empty;

        SysDrive.Text = snapshot.PrimaryDriveUsedPercent is double dp && snapshot.PrimaryDriveName is not null
            ? $"Диск {snapshot.PrimaryDriveName}: занято {dp:0}%"
            : string.Empty;

        // SYS-6: the OTHER fixed drives, fullest first — the primary drive
        // already has its own line directly above, so exclude it here
        // (on a single-drive machine this line stays empty).
        IEnumerable<DriveUsage> otherDrives = snapshot.Drives ?? Array.Empty<DriveUsage>();
        if (!string.IsNullOrEmpty(snapshot.PrimaryDriveName))
        {
            otherDrives = otherDrives.Where(d =>
                d is not null && !string.Equals(d.Name, snapshot.PrimaryDriveName, StringComparison.OrdinalIgnoreCase));
        }

        SysDrives.Text = DriveListFormatter.FormatLines(otherDrives);

        // SYS-3: machine uptime; empty line when the value is unknown.
        SysUptime.Text = snapshot.Uptime is { } uptime && DurationFormatter.Format(uptime) is { Length: > 0 } uptimeText
            ? $"Работает: {uptimeText}"
            : string.Empty;

        // SYS-12: both rankings from ONE enumeration (was two GetProcesses passes).
        var (topMemory, topCpu) = _systemModule.Monitor.SampleTopProcesses(3);
        SysTop.Text = topMemory.Count > 0
            ? "Топ по памяти: " + string.Join(" · ", topMemory.Select(p => $"{p.Name} {ByteFormatter.Format(p.WorkingSetBytes)}"))
            : string.Empty;
        // SYS-9: busiest process by sampled CPU% (empty below 1% / unknown).
        SysCpuTop.Text = TopCpuFormatter.FormatTopCpuLine(topCpu);
    }

    // ---------------------------------------------------------------- media

    private async Task RefreshMediaAsync()
    {
        try
        {
            var media = await _mediaModule.Service.GetStateAsync();
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => ApplyMediaState(media));
                return;
            }

            ApplyMediaState(media);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"media refresh failed: {ex.Message}");
        }
    }

    // MED-4: while expanded, re-project the last SMTC anchor every second
    // so the bar/clock actually move during playback (SMTC itself only
    // raises change events on seek/track boundaries). Tick is started and
    // stopped with the Expanded state in SetState — no idle wakeups.
    private void OnMediaTick(object? sender, EventArgs e)
    {
        // Skip when nothing can move: no session, or paused (projection is
        // static then). Playing-but-anchorless still re-applies harmlessly
        // until the next SMTC event lands a fresh state.
        if (_lastMediaState is { IsAvailable: true, IsPlaying: true } media)
        {
            ApplyMediaState(media);
        }
    }

    // MED-5: session chip tapped — the service re-picks by KEY (review: a
    // positional Tag from a stale snapshot could select the wrong app after
    // re-enumeration) and raises Changed, flowing back through
    // RefreshMediaAsync like any SMTC event.
    private void MediaSessionChip_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        if (sender is Button { Tag: string key })
        {
            _ = _mediaModule.Service.SelectSessionByKeyAsync(key);
        }
    }

    private string? _mediaChipSignature; // MED-5: chips rebuild only on change (1s tick-safe)

    // MED-5 review: chips snapshot theme brushes via SetThemeButtonState, so
    // a theme/accent switch must force a rebuild (signature reset + repaint
    // from the last state). Null-safe on the ctor path (no media state yet).
    private void RepaintMediaSessionChips()
    {
        _mediaChipSignature = null;
        if (_lastMediaState is { } state)
        {
            RefreshMediaSessionChips(state);
        }
    }

    private void RefreshMediaSessionChips(MediaService.MediaState media)
    {
        string signature = media.Sessions is null
            ? "<none>"
            : string.Join("|", media.Sessions.Select(s => $"{s.Index}:{s.Key}:{(s.IsPlaying ? 1 : 0)}"))
              + $"#{media.SelectedSessionIndex}";
        if (signature == _mediaChipSignature)
        {
            return;
        }

        _mediaChipSignature = signature;
        MediaSessionPanel.Children.Clear();
        MediaSessionPanel.Visibility = MediaSessionPicker.ShouldShowSwitcher(media.Sessions)
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (media.Sessions is null)
        {
            return;
        }

        foreach (var info in media.Sessions)
        {
            string label = ForegroundLabel.FormatSourceApp(info.Key);
            if (label.Length == 0)
            {
                label = $"Сессия {info.Index + 1}";
            }

            var chip = new Button
            {
                Content = info.IsPlaying ? $"▶ {label}" : label,
                Tag = info.Key,
                Style = (Style)FindResource("IconButton"),
                // IconButton fixes Width=28 — chips must size to content.
                Width = double.NaN,
                Height = 22,
                MaxWidth = 110,
                FontSize = 10,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 0, 6, 0),
            };
            chip.Click += MediaSessionChip_Click;
            SetThemeButtonState(chip, info.Index == media.SelectedSessionIndex);
            MediaSessionPanel.Children.Add(chip);
        }
    }

    private void ApplyMediaState(MediaService.MediaState media)
    {
        _lastMediaState = media;
        RefreshMediaSessionChips(media);
        if (!media.IsAvailable || string.IsNullOrWhiteSpace(media.Title))
        {
            MediaTitle.Text = "Ничего не воспроизводится";
            MediaArtist.Text = string.Empty;
            _mediaSeekDragging = false;
            MediaSeek.Value = 0;
            MediaSeek.IsEnabled = false;
            MediaPosition.Text = "0:00";
            MediaDuration.Text = "-0:00";
            IdleMediaText.Text = string.Empty;
            PlayPauseIcon.Data = (Geometry)FindResource("Icon.Play");
            AutomationProperties.SetName(PlayPauseButton, "Воспроизвести"); // A11Y-1: icon-only needs a spoken name
            PlayPauseButton.ToolTip = "Воспроизвести";
            return;
        }

        MediaTitle.Text = media.Title;
        // MED-3: show the session's source app next to the artist
        // ("Artist · Spotify"); source alone when the track has no artist.
        string sourceApp = ForegroundLabel.FormatSourceApp(media.SourceAppId);
        MediaArtist.Text = (media.Artist.Trim(), sourceApp) switch
        {
            (var a, var s) when a.Length > 0 && s.Length > 0 => $"{a} · {s}",
            (var a, _) when a.Length > 0 => a,
            (_, var s) => s,
        };
        IdleMediaText.Text = string.IsNullOrWhiteSpace(media.Artist) ? media.Title : $"{media.Title} — {media.Artist}";

        // MED-4: project the SMTC anchor to now (frozen between SMTC events).
        // MED-6: while the user drags the seek bar, the thumb and the clock
        // belong to the drag — periodic refreshes must not fight them.
        TimeSpan position = MediaTimeFormatter.ProjectPosition(
            media.Position, media.Duration, media.PositionUpdatedAt, media.PlaybackRate, media.IsPlaying, DateTimeOffset.Now);
        MediaSeek.IsEnabled = media.Duration.TotalSeconds > 0;
        if (!_mediaSeekDragging)
        {
            MediaSeek.Value = MediaTimeFormatter.Percent(position, media.Duration);
            MediaPosition.Text = MediaTimeFormatter.Format(position);
        }
        else if (MediaSeekTarget.TryCompute(
            media.Duration, media.MinSeekTime, media.MaxSeekTime, MediaSeek.Value, out var dragTarget))
        {
            // Review MED-6: the clock follows the drag, not the live position.
            MediaPosition.Text = MediaTimeFormatter.Format(dragTarget);
        }

        MediaDuration.Text = MediaTimeFormatter.FormatRemaining(media.Duration, position);
        PlayPauseIcon.Data = (Geometry)FindResource(media.IsPlaying ? "Icon.Pause" : "Icon.Play");
        AutomationProperties.SetName(PlayPauseButton, media.IsPlaying ? "Пауза" : "Воспроизвести"); // A11Y-1
        PlayPauseButton.ToolTip = media.IsPlaying ? "Пауза" : "Воспроизвести";

        if (media.AlbumArtPng is { Length: > 0 } art)
        {
            int hash = art.GetHashCode();
            if (hash != _lastArtHash)
            {
                _lastArtHash = hash;
                try
                {
                    using var ms = new MemoryStream(art);
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = ms;
                    image.EndInit();
                    image.Freeze();
                    AlbumArt.Source = image;
                }
                catch { AlbumArt.Source = null; }
            }
        }
        else if (_lastArtHash != 0)
        {
            _lastArtHash = 0;
            AlbumArt.Source = null;
        }
    }

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        await _mediaModule.Service.TogglePlayPauseAsync();
        await RefreshMediaAsync();
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        await _mediaModule.Service.NextAsync();
        await RefreshMediaAsync();
    }

    private async void PrevButton_Click(object sender, RoutedEventArgs e)
    {
        await _mediaModule.Service.PreviousAsync();
        await RefreshMediaAsync();
    }

    // MED-6: seek bar. Thumb drags move only the thumb (ApplyMediaState skips
    // value+clock while _mediaSeekDragging); the actual seek commits once —
    // on drag release, track click, or Enter — through Core clamping. The
    // dragging guard stays up across the async commit (review), so the 1s
    // projection tick cannot snap the thumb back mid-seek; on failure the
    // refresh re-applies the true state (thumb/clock revert honestly).
    // async void matches the transport handlers above; exceptions surface
    // via DispatcherUnhandledException (island survives, per CLAUDE.md).
    private bool _mediaSeekDragging;

    private void MediaSeek_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        _mediaSeekDragging = true;

    private async void MediaSeek_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        await CommitMediaSeekAsync(MediaSeek.Value);

    // Review MED-6: track clicks (IsMoveToPointEnabled) raise no Drag events.
    // Preview tunnels before the track button applies move-to-point, so read
    // Value only after the current input has been processed (deferral below).
    private async void MediaSeek_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mediaSeekDragging || _lastMediaState is null)
        {
            return;
        }

        // Defer to after the track's own mouse handling updates Value.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Input);
        if (_mediaSeekDragging)
        {
            return; // turned into a real drag meanwhile
        }

        await CommitMediaSeekAsync(MediaSeek.Value);
    }

    private async void MediaSeek_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !_mediaSeekDragging && _lastMediaState is not null)
        {
            e.Handled = true;
            await CommitMediaSeekAsync(MediaSeek.Value);
        }
        else if (e.Key is Key.Left or Key.Right or Key.PageUp or Key.PageDown)
        {
            // Keyboard adjustment pending Enter: hold the tick off the value.
            _mediaSeekDragging = true;
        }
    }

    private async Task CommitMediaSeekAsync(double percent)
    {
        try
        {
            if (_lastMediaState is not { } media)
            {
                return;
            }

            if (!MediaSeekTarget.TryCompute(media.Duration, media.MinSeekTime, media.MaxSeekTime, percent, out var target))
            {
                return;
            }

            if (await _mediaModule.Service.TrySeekAsync(target))
            {
                await RefreshMediaAsync();
            }
            else
            {
                // Refused (or session can't seek): re-apply the true
                // position instead of leaving the thumb lying.
                await RefreshMediaAsync();
            }
        }
        finally
        {
            _mediaSeekDragging = false;
        }
    }

    // ---------------------------------------------------------------- volume

    private int _volumeReadAttempts;

    private void RefreshVolumeUi()
    {
        double? volume = AudioVolume.GetScalar();
        if (volume is null && _volumeReadAttempts < 2)
        {
            // Endpoint can be briefly unavailable (device switch); retry shortly.
            _volumeReadAttempts++;
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            retry.Tick += (_, _) => { retry.Stop(); RefreshVolumeUi(); };
            retry.Start();
            return;
        }

        _volumeReadAttempts = 0;
        bool? muted = AudioVolume.GetMute();
        _settingVolume = true;
        try
        {
            if (volume is double v)
            {
                VolumeSlider.Value = v * 100;
                VolumeLabel.Text = $"{v * 100:0}%";
            }
            else
            {
                VolumeLabel.Text = "—";
            }

            VolumeIcon.Data = (Geometry)FindResource(muted == true ? "Icon.Mute" : "Icon.Volume");
            // A11Y-1: spoken name follows the toggle state (action, not state).
            AutomationProperties.SetName(MuteButton, muted == true ? "Включить звук" : "Выключить звук");
            MuteButton.ToolTip = muted == true ? "Включить звук" : "Выключить звук";
        }
        finally
        {
            _settingVolume = false;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Fires during InitializeComponent before VolumeLabel exists — guard against init order.
        if (_settingVolume || VolumeLabel is null) return;
        double value = e.NewValue / 100.0;
        AudioVolume.SetScalar(value);
        VolumeLabel.Text = $"{e.NewValue:0}%";
        if (value > 0 && AudioVolume.GetMute() == true)
        {
            AudioVolume.SetMute(false);
            VolumeIcon.Data = (Geometry)FindResource("Icon.Volume");
            AutomationProperties.SetName(MuteButton, "Выключить звук"); // A11Y-1 (unmuted via slider)
            MuteButton.ToolTip = "Выключить звук";
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        bool currentlyMuted = AudioVolume.GetMute() ?? false;
        AudioVolume.SetMute(!currentlyMuted);
        VolumeIcon.Data = (Geometry)FindResource(currentlyMuted ? "Icon.Volume" : "Icon.Mute");
        AutomationProperties.SetName(MuteButton, currentlyMuted ? "Выключить звук" : "Включить звук"); // A11Y-1
        MuteButton.ToolTip = currentlyMuted ? "Выключить звук" : "Включить звук";
    }

    // ---------------------------------------------------------------- development (DEV-1)

    // DEV-7: pick the repository folder for the dev panel. The folder must
    // be a git worktree; anything else is rejected with the current choice
    // kept (honest status, no silent swap to an unrelated directory).
    private void DevFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var dialog = new OpenFolderDialog
        {
            Title = "Папка репозитория для панели разработки",
        };
        if (!string.IsNullOrWhiteSpace(_settings.DevProjectPath)
            && Directory.Exists(_settings.DevProjectPath))
        {
            dialog.InitialDirectory = _settings.DevProjectPath;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string picked = DevProjectPathRule.Sanitize(dialog.FolderName);
        if (picked.Length == 0 || !DevProjectService.IsGitWorktree(picked))
        {
            DevCurrentTask.Text = "Папка не похожа на git-репозиторий — выбор не изменён.";
            return;
        }

        _settings.DevProjectPath = picked;
        SaveSettings();
        _ = RefreshDevUiAsync();
    }

    // DEV-8: open the EFFECTIVE repository folder (the one the panel is
    // showing) in Explorer. Path comes from the last applied snapshot, so
    // it can never diverge from the card; missing folder gets an honest
    // status instead of a silent no-op.
    private void DevOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        string? path = _lastDevRepoPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            DevCurrentTask.Text = "Репозиторий не найден — открывать нечего.";
            return;
        }

        try
        {
            // Disposing the wrapper handle does not affect Explorer (review minor).
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dev open folder failed: {ex.Message}");
            DevCurrentTask.Text = "Не удалось открыть папку (см. лог).";
        }
    }

    private async Task RefreshDevUiAsync()
    {
        int generation = ++_devRefreshGeneration;
        try
        {
            var snapshot = await _devService.LoadAsync();
            await Dispatcher.InvokeAsync(() =>
            {
                if (generation != _devRefreshGeneration)
                {
                    return; // superseded by a newer refresh (review)
                }
                _lastDevRepoPath = snapshot.RepoPath;
                // DEV-9: Home page one-liner from the SAME snapshot (single
                // writer, generation-guarded like the card). Null repo or an
                // all-empty format hides the line — never a stale/fabricated one.
                if (snapshot.RepoPath is null)
                {
                    HomeDevSummary.Visibility = Visibility.Collapsed;
                    HomeDevSummary.Text = string.Empty;
                }
                else
                {
                    string summary = DevSummaryFormatter.Format(
                        snapshot.Branch, snapshot.DirtyCount, snapshot.Backlog.OpenItems.Count);
                    HomeDevSummary.Text = summary;
                    HomeDevSummary.Visibility = summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    HomeDevSummary.ToolTip = $"Репозиторий: {snapshot.RepoPath}";
                }

                // DEV-7: the button tooltip always names the effective repo.
                DevFolderButton.ToolTip = snapshot.RepoPath is null
                    ? "Репозиторий не найден — выберите папку кнопкой «Папка…»"
                    : $"Репозиторий: {snapshot.RepoPath}";
                if (snapshot.RepoPath is null)
                {
                    DevCurrentTask.Text = "Репозиторий не найден";
                    DevLastDone.Text = "Выберите папку кнопкой «Папка…» или укажите NEXUS_ISLAND_REPO.";
                    DevBacklog.Text = string.Empty;
                    DevBranch.Text = string.Empty;
                    DevCommits.Text = string.Empty;
                    return;
                }

                DevCurrentTask.Text = string.IsNullOrWhiteSpace(snapshot.State.CurrentTask)
                    ? "Текущая задача не указана"
                    : snapshot.State.CurrentTask;
                DevLastDone.Text = string.IsNullOrWhiteSpace(snapshot.State.LastCompletedTask)
                    ? string.Empty
                    : "Готово: " + LastSentence(snapshot.State.LastCompletedTask);
                DevBacklog.Text = snapshot.Backlog.OpenItems.Count == 0
                    ? "Бэклог пуст"
                    : $"В бэклоге открыто: {snapshot.Backlog.OpenItems.Count} · " +
                      string.Join(", ", snapshot.Backlog.OpenItems.Take(6).Select(i => i.Id));
                // DEV-4: sync offset vs upstream; silent when unknown/zero.
                string syncSuffix = (snapshot.Ahead, snapshot.Behind) switch
                {
                    (> 0, > 0) => $" · ↑{snapshot.Ahead} ↓{snapshot.Behind}",
                    (> 0, _) => $" · ↑{snapshot.Ahead}",
                    (_, > 0) => $" · ↓{snapshot.Behind}",
                    _ => string.Empty,
                };
                DevBranch.Text = (string.IsNullOrWhiteSpace(snapshot.Branch)
                        ? "Ветка: —"
                        : $"Ветка: {snapshot.Branch}")
                    + (snapshot.DirtyCount > 0
                        ? $" · изменений: {snapshot.DirtyCount}"
                        : snapshot.DirtyCount == 0 ? " · чисто" : string.Empty)
                    + syncSuffix;
                // DEV-6: Russian relative age from the %ct timestamp when
                // available; git's own %cr text remains the fallback.
                DateTimeOffset devNow = DateTimeOffset.Now;
                DevCommits.Text = snapshot.Commits.Count == 0
                    ? "Коммиты: —"
                    : string.Join("\n", snapshot.Commits.Take(4).Select(c =>
                        $"{c.Hash} {CommitSubjectFormatter.Format(c.Subject)} ({(c.CommittedAt is { } at ? RelativeTime.Format(at, devNow) : c.RelativeDate)})"));
            });
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dev panel refresh failed: {ex.Message}");
        }
    }

    private static string LastSentence(string text)
    {
        // Keep the card compact: last completed bullet can be long; show its tail clause.
        string trimmed = text.Trim();
        return trimmed.Length <= 220 ? trimmed : "…" + trimmed[^219..];
    }

    // ---------------------------------------------------------------- AI assistant (AI-1)
    // Explicit user prompt only. The key is loaded from DPAPI storage per request
    // and never copied into settings or logs; clipboard content is never sent.

    private const string AiKeyName = "ai-api-key";
    private List<string>? _aiModels;

    /// <summary>SRV-2: last known endpoint reachability — null until the first
    /// /models check completes. Kept so ApplyTheme can repaint the dot from
    /// the new theme's brushes instead of leaving it in the old theme's colors.</summary>
    private bool? _aiEndpointReachable;
    private CancellationTokenSource? _aiStreamCts;
    private AiConversation? _conversation;

    /// <summary>(Re)builds the in-memory conversation from the active preset and,
    /// when history is enabled, the persisted dialog (AI-3). System prompt is
    /// never persisted — only user/assistant turns live in the DB.</summary>
    private void InitAiConversation()
    {
        AiHistoryCheckBox.IsChecked = _settings.AiHistoryEnabled;
        RefreshAiPresetChips();
        string? lastAssistant = ReloadConversationFromDb();
        if (!string.IsNullOrWhiteSpace(lastAssistant))
        {
            AiAnswer.Text = lastAssistant;
        }
    }

    /// <summary>Rebuilds memory from the DB (history off = preset system only).
    /// Returns the last assistant text, or null. Loads one row less than the
    /// in-memory cap so a pair-aligned history needs no trimming, then drops
    /// any leading assistant orphan a legacy/misaligned cut may have left.</summary>
    private string? ReloadConversationFromDb()
    {
        _conversation = new AiConversation(AiPresets.ById(_settings.AiPresetId));
        if (!_settings.AiHistoryEnabled)
        {
            return null;
        }

        string? lastAssistant = null;
        foreach (var (role, content) in Db.LoadAiConversation(AiConversation.MaxMessages - 1))
        {
            _conversation.AppendLoaded(role, content);
            if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                lastAssistant = content;
            }
        }

        _conversation.DropLeadingAssistantTurns();
        return lastAssistant;
    }

    private void RefreshAiPresetChips()
    {
        AiPresetPanel.Children.Clear();
        var style = TryFindResource("IconButton") as Style;
        var accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush;
        foreach (AiPreset preset in AiPresets.All)
        {
            var chip = new Button
            {
                Content = preset.Name,
                Tag = preset.Id,
                Style = style,
                Width = double.NaN,
                MinWidth = 72,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 4),
            };
            if (string.Equals(preset.Id, _settings.AiPresetId, StringComparison.OrdinalIgnoreCase))
            {
                chip.FontWeight = FontWeights.SemiBold;
                if (accent is not null)
                {
                    chip.Foreground = accent;
                }
            }

            chip.Click += AiPreset_Click;
            AiPresetPanel.Children.Add(chip);
        }
    }

    private void AiPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        AiPreset preset = AiPresets.ById(id);
        _settings.AiPresetId = preset.Id;
        SaveSettings();
        _conversation?.SetPreset(preset); // turns stay, system prompt swaps (AI-3)
        RefreshAiPresetChips();
    }

    private void AiHistory_Click(object sender, RoutedEventArgs e)
    {
        _settings.AiHistoryEnabled = AiHistoryCheckBox.IsChecked == true;
        SaveSettings();
        if (_settings.AiHistoryEnabled)
        {
            InitAiConversation(); // resume the persisted dialog
        }
    }

    private void AiClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!Db.ClearAiConversation())
        {
            // Do not claim success: reload so memory matches what is still stored.
            ReloadConversationFromDb();
            AiAnswer.Text = "Не удалось очистить диалог (см. лог).";
            return;
        }

        _conversation?.Clear();
        _aiLastAnswerText = string.Empty;
        _aiLastPrompt = string.Empty; // AI-4: no dialog, no retry source
        AiRetryButton.Visibility = Visibility.Collapsed;
        AiAnswer.Text = "Диалог очищен.";
    }

    private void RefreshAiKeyStatus()
    {
        try
        {
            // Load-based, not existence-based: a corrupt/copied blob must not
            // report "saved" while requests silently go out without a key.
            string? loaded = _secretStore.TryLoad(AiKeyName);
            AiKeyStatus.Text = loaded is not null
                ? "ключ сохранён (DPAPI)"
                : _secretStore.Exists(AiKeyName) ? "повреждён" : "не задан";
        }
        catch (Exception ex)
        {
            FileLogger.Write($"ai key status failed: {ex.Message}");
            AiKeyStatus.Text = "не задан";
        }
    }

    private void AiEndpoint_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        PersistAiEndpointFromUi();
    }

    private void PersistAiEndpointFromUi()
    {
        _settings.AiBaseUrl = AiBaseUrlBox.Text ?? string.Empty;
        _settings.AiModel = AiModelBox.Text ?? string.Empty;
        SaveSettings();
        // Reflect sanitized values back (an invalid base URL falls back to the default).
        AiBaseUrlBox.Text = _settings.AiBaseUrl;
        AiModelBox.Text = _settings.AiModel;
        // SRV-2: the endpoint value just changed (or was re-sanitized), so the
        // last reachability verdict no longer describes it — back to grey
        // until the next /models check. Note the manual-fetch path calls this
        // BEFORE fetching, so the verdict is repainted right after anyway.
        SetAiEndpointHealth(null);
    }

    private void AiSaveKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string key = AiKeyBox.Password?.Trim() ?? string.Empty;
            if (key.Length == 0)
            {
                AiAnswer.Text = "Вставьте ключ, затем нажмите «Сохранить».";
                return;
            }

            // Validate with the same rules the client applies per request, so an
            // unusable key fails now (with a key-free message), not at Ask time.
            string? validatedKey = AiChatClient.ValidateApiKey(key);
            if (string.IsNullOrEmpty(validatedKey))
            {
                AiAnswer.Text = "Вставьте ключ, затем нажмите «Сохранить».";
                return;
            }

            _secretStore.Save(AiKeyName, validatedKey);
            AiKeyBox.Clear();
            RefreshAiKeyStatus();
            AiAnswer.Text = "Ключ сохранён в зашифрованном виде (DPAPI, текущий пользователь).";
        }
        catch (ArgumentException ex)
        {
            AiAnswer.Text = ex.Message;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"ai key save failed: {ex.Message}");
            AiAnswer.Text = "Не удалось сохранить ключ.";
        }
    }

    private async void AiFetchModels_Click(object sender, RoutedEventArgs e)
    {
        // Second click while the picker is open just closes it (no refetch).
        if (AiModelsPanel.Visibility == Visibility.Visible)
        {
            AiModelsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        await RefreshAiModelsAsync(auto: false);
    }

    private void OpenAiModelsPanel()
    {
        ApplyAiModelFilter();
        AiModelsPanel.Visibility = Visibility.Visible;
    }

    private void ApplyAiModelFilter()
    {
        if (_aiModels is null)
        {
            AiModelsList.ItemsSource = null;
            return;
        }

        string filter = (AiModelFilterBox.Text ?? string.Empty).Trim();
        AiModelsList.ItemsSource = _aiModels
            .Where(id => filter.Length == 0 || id.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void AiModelFilter_TextChanged(object sender, TextChangedEventArgs e) => ApplyAiModelFilter();

    private void AiModelQuickFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            AiModelFilterBox.Text = tag == "all" ? string.Empty : tag;
        }
    }

    private void AiModelsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AiModelsList.SelectedItem is string id)
        {
            AiModelBox.Text = id;
            AiModelsPanel.Visibility = Visibility.Collapsed;
            PersistAiEndpointFromUi();
        }
    }

    /// <summary>
    /// Asks the configured endpoint for its model list (GET /models). On the local
    /// FCC server this returns the advertised ids; claude-fable-5-2 is FCC's
    /// auto-switching entry point, so it becomes the selection when the current
    /// model is not offered by the endpoint.
    /// </summary>
    /// <summary>SRV-2: paints the endpoint-health dot next to the model label.
    /// Green = reachable (a /models response arrived, even an empty one),
    /// red = unreachable/error, grey = not checked yet for the current
    /// endpoint value. The state is remembered in _aiEndpointReachable so
    /// ApplyTheme can repaint it from the new theme's brushes.</summary>
    private void SetAiEndpointHealth(bool? reachable)
    {
        _aiEndpointReachable = reachable;
        AiEndpointHealthDot.Fill = reachable switch
        {
            true => (Brush)FindResource("SuccessBrush"),
            false => (Brush)FindResource("DangerBrush"),
            null => (Brush)FindResource("TextSecondaryBrush"),
        };
        AiEndpointHealthDot.ToolTip = reachable switch
        {
            true => $"Эндпоинт доступен · проверено {DateTime.Now:HH:mm:ss}",
            false => $"Эндпоинт недоступен · проверено {DateTime.Now:HH:mm:ss}",
            null => "Здоровье эндпоинта: ещё не проверялся",
        };
    }

    private async Task RefreshAiModelsAsync(bool auto)
    {
        if (!auto)
        {
            PersistAiEndpointFromUi();
        }

        AiChatConfig config;
        try
        {
            config = new AiChatConfig(_settings.AiBaseUrl, _settings.AiModel);
        }
        catch (ArgumentException ex)
        {
            SetAiEndpointHealth(false);
            AiModelsStatus.Text = "Некорректный эндпоинт";
            if (!auto)
            {
                AiAnswer.Text = $"Некорректная конфигурация AI: {ex.Message}";
            }

            return;
        }

        string? apiKey = _secretStore.TryLoad(AiKeyName);
        AiModelsButton.IsEnabled = false;
        AiModelsStatus.Text = "Запрашиваю модели…";
        var latency = Stopwatch.StartNew();
        try
        {
            using var client = new AiChatClient(config);
            IReadOnlyList<string> ids = await client.ListModelIdsAsync(apiKey);
            latency.Stop();
            SetAiEndpointHealth(true);
            _aiModels = ids.ToList();
            AiModelsStatus.Text = ids.Count == 0
                ? $"Эндпоинт не вернул модели · {latency.ElapsedMilliseconds} мс"
                : $"Модели эндпоинта: {ids.Count} · {latency.ElapsedMilliseconds} мс (по умолчанию {AiChatConfig.DefaultModel})";

            bool switched = false;
            if (ids.Count > 0
                && !ids.Contains(_settings.AiModel, StringComparer.Ordinal)
                && ids.Contains(AiChatConfig.DefaultModel, StringComparer.Ordinal))
            {
                _settings.AiModel = AiChatConfig.DefaultModel;
                SaveSettings();
                AiModelBox.Text = _settings.AiModel;
                switched = true;
            }

            if (!auto && ids.Count > 0)
            {
                OpenAiModelsPanel();
            }
        }
        catch (AiChatException ex)
        {
            SetAiEndpointHealth(false);
            AiModelsStatus.Text = auto ? "FCC недоступен — укажите эндпоинт вручную" : ex.Message;
            if (!auto)
            {
                AiAnswer.Text = ex.Message;
            }
        }
        catch (ArgumentException ex)
        {
            SetAiEndpointHealth(false);
            AiModelsStatus.Text = ex.Message;
            if (!auto)
            {
                AiAnswer.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            SetAiEndpointHealth(false);
            FileLogger.Write($"ai models fetch failed: {ex.Message}");
            AiModelsStatus.Text = "Не удалось получить модели";
        }
        finally
        {
            AiModelsButton.IsEnabled = true;
        }
    }

    // SRV-3: session-only AI counters (never persisted, reset on restart).
    private int _aiSessionRequests;
    private int _aiSessionAnswers;
    private long _aiSessionAnswerChars;

    private void RecordAiSessionAsk(string answerText)
    {
        _aiSessionRequests++;
        if (!string.IsNullOrWhiteSpace(answerText))
        {
            _aiSessionAnswers++;
            _aiSessionAnswerChars += answerText.Length;
        }

        AiStatsText.Text =
            $"За сессию: {_aiSessionRequests} {Plural(_aiSessionRequests, "запрос", "запроса", "запросов")} · " +
            $"{_aiSessionAnswers} {Plural(_aiSessionAnswers, "ответ", "ответа", "ответов")} · " +
            $"{_aiSessionAnswerChars} {Plural(_aiSessionAnswerChars, "символ", "символа", "символов")}";
        AiStatsText.Visibility = Visibility.Visible;
    }

    /// <summary>Russian plural form picker (same rule as
    /// ForegroundLabel's private helper; kept local to avoid widening
    /// Core API for a display string).</summary>
    private static string Plural(long n, string one, string few, string many)
    {
        long mod10 = n % 10;
        long mod100 = n % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14))
        {
            return few;
        }

        return many;
    }

    private async void AiAsk_Click(object sender, RoutedEventArgs e)
    {
        string prompt = AiPromptBox.Text?.Trim() ?? string.Empty;
        if (prompt.Length == 0)
        {
            AiAnswer.Text = "Введите вопрос.";
            return;
        }

        AiPromptBox.Clear(); // AI-5: the prompt is captured; the box starts empty for the next turn
        _aiLastPrompt = prompt; // AI-4: retry source — kept until a new ask replaces it
        AiRetryButton.Visibility = Visibility.Collapsed;
        PersistAiEndpointFromUi();

        AiChatConfig config;
        try
        {
            config = new AiChatConfig(_settings.AiBaseUrl, _settings.AiModel);
        }
        catch (ArgumentException ex)
        {
            AiAnswer.Text = $"Некорректная конфигурация AI: {ex.Message}";
            // AI-6 review: the prompt was already captured+cared from the box —
            // arm Retry so "fix the model/endpoint, press Retry" works here too
            // (the streaming finally never runs on this early return). SRV-3
            // boundary untouched: pre-flight still does not count as a request.
            AiRetryButton.Visibility = Visibility.Visible;
            return;
        }

        string? apiKey = _secretStore.TryLoad(AiKeyName);
        var cts = new CancellationTokenSource();
        _aiStreamCts = cts;
        AiAskButton.IsEnabled = false;
        // Preset/history/clear controls are frozen mid-stream (AI-3 review):
        // toggling or clearing under a live stream would race the persist block.
        AiPresetPanel.IsEnabled = false;
        AiHistoryCheckBox.IsEnabled = false;
        AiClearButton.IsEnabled = false;
        AiCopyButton.IsEnabled = false; // no copying a mid-stream partial
        AiCancelButton.Visibility = Visibility.Visible;
        AiAnswer.Text = string.Empty;
        _aiLastAnswerText = string.Empty; // previous answer no longer copyable mid-stream

        var buffer = new StringBuilder();
        bool askFailed = false; // AI-4: any catch arms the Retry button in finally
        var throttle = Stopwatch.StartNew();
        try
        {
            using var client = new AiChatClient(config);

            // AI-3: with history on, the whole remembered dialog goes to the
            // endpoint; with it off, only preset system + this question.
            AiConversation? conversation = _conversation;
            bool remember = _settings.AiHistoryEnabled && conversation is not null;
            List<AiMessage> request;
            if (remember)
            {
                request = conversation!.Messages.ToList();
                request.Add(AiMessage.User(prompt));
            }
            else
            {
                request = new List<AiMessage>
                {
                    AiMessage.System(AiPresets.ById(_settings.AiPresetId).SystemPrompt),
                    AiMessage.User(prompt),
                };
            }

            string full = await client.CompleteStreamingAsync(
                request,
                apiKey,
                async delta =>
                {
                    buffer.Append(delta);
                    if (throttle.ElapsedMilliseconds >= 100)
                    {
                        throttle.Restart();
                        string snapshot = buffer.ToString();
                        await Dispatcher.InvokeAsync(() => AiAnswer.Text = snapshot);
                    }
                },
                cancellationToken: cts.Token);

            // Only a completed, non-empty stream enters the remembered dialog
            // (AI-3): cancelled/errored partials stay visible but are not
            // persisted, and an empty answer leaves no orphan user turn. The
            // pair is written atomically; on failure memory is rebuilt from
            // the DB so the two never silently diverge. The conversation
            // instance is re-checked in case it was replaced mid-stream.
            if (remember
                && !string.IsNullOrWhiteSpace(full)
                && ReferenceEquals(_conversation, conversation)
                && _settings.AiHistoryEnabled)
            {
                if (Db.AppendAiTurn(prompt, full))
                {
                    conversation!.AddUser(prompt);
                    conversation.AddAssistant(full);
                }
                else
                {
                    FileLogger.Write("ai: dialog turn persist failed, reloading memory from DB");
                    ReloadConversationFromDb();
                }
            }

            AiAnswer.Text = full.Length == 0 ? "(пустой ответ)" : full;
            _aiLastAnswerText = full.Length == 0 ? string.Empty : full;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            askFailed = true;
            AiAnswer.Text = buffer.Length == 0 ? "Запрос отменён." : buffer.ToString() + "\n[остановлено]";
            _aiLastAnswerText = buffer.ToString();
        }
        catch (AiChatException ex)
        {
            askFailed = true;
            AiAnswer.Text = buffer.Length == 0 ? ex.Message : buffer.ToString() + $"\n[ошибка: {ex.Message}]";
            _aiLastAnswerText = buffer.ToString();
        }
        catch (ArgumentException ex)
        {
            askFailed = true;
            // E.g. a previously stored key with characters invalid for Bearer:
            // the message is key-free by construction, so show it directly.
            // SRV-3 review: _aiLastAnswerText deliberately stays "" here —
            // no answer was produced, so the stream offsets copy the
            // request-only accounting below.
            AiAnswer.Text = ex.Message;
        }
        catch (Exception ex)
        {
            askFailed = true;
            FileLogger.Write($"ai ask failed: {ex.Message}");
            AiAnswer.Text = buffer.Length == 0 ? "Ошибка запроса к AI. Подробности в логе." : buffer.ToString();
            _aiLastAnswerText = buffer.ToString();
        }
        finally
        {
            AiAskButton.IsEnabled = true;
            AiPresetPanel.IsEnabled = true;
            AiHistoryCheckBox.IsEnabled = true;
            AiClearButton.IsEnabled = true;
            AiCopyButton.IsEnabled = true;
            AiCancelButton.Visibility = Visibility.Collapsed;
            // AI-4: Retry appears only after a failed/cancelled attempt with a
            // captured prompt; a fresh ask hides it again at capture time.
            AiRetryButton.Visibility = askFailed && !string.IsNullOrWhiteSpace(_aiLastPrompt)
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (ReferenceEquals(_aiStreamCts, cts))
            {
                _aiStreamCts = null;
            }

            cts.Dispose();

            // SRV-3 (review follow-up): recorded LAST, after the control
            // restore, so even an unguarded failure could not wedge the
            // page. Boundary, stated plainly: asks that entered this
            // try/streaming block count as requests — including the
            // mid-try key-validation ArgumentException — while the
            // pre-flight invalid-config return above does not (it never
            // reached the endpoint layer). _aiLastAnswerText holds the
            // visible answer (full or partial); "" = request only.
            try
            {
                RecordAiSessionAsk(_aiLastAnswerText);
            }
            catch (Exception ex)
            {
                FileLogger.Write($"ai session stats failed: {ex.Message}");
            }
        }
    }

    private void AiCancel_Click(object sender, RoutedEventArgs e)
    {
        try { _aiStreamCts?.Cancel(); } catch { /* stream already finished */ }
    }

    private int _aiCopyFeedbackGeneration;

    /// <summary>Last REAL answer text (AI-4 provenance): set wherever AiAsk
    /// displays an answer or a partial, cleared on a new ask and on dialog
    /// clear. The copy button copies this — never the shared status label,
    /// whose occupants (hints, errors, "Диалог очищен.") are not answers.</summary>
    private string _aiLastAnswerText = string.Empty;

    /// <summary>AI-4: last prompt actually sent (retry source). Session-only
    /// by design — like the answer text, it never persists across restarts.</summary>
    private string _aiLastPrompt = string.Empty;

    /// <summary>AI-4: re-sends the last prompt through the normal ask path
    /// (the prompt box refill is only the capture mechanism — AiAsk_Click
    /// reads and clears it synchronously, so no draft of the user's is ever
    /// shown mid-retry). Failure paths of the previous attempt re-arm the
    /// button via AiAsk_Click's finally (or the pre-flight config catch);
    /// cancelled/partial attempts were never persisted to the dialog, so a
    /// retry cannot duplicate a turn — success persists the pair exactly
    /// once, as any ask does.</summary>
    private void AiRetry_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (string.IsNullOrWhiteSpace(_aiLastPrompt)) return;
        // AI-6 review (latent hardening): never re-enter mid-stream — a second
        // ask would overwrite _aiStreamCts and race the shared answer state.
        // Unreachable today (Retry is collapsed while streaming), cheap insurance.
        if (_aiStreamCts is not null) return;
        AiPromptBox.Text = _aiLastPrompt; // capture mechanism only — AiAsk_Click reads then clears synchronously; no repaint intervenes (review honesty fix)
        AiAsk_Click(this, new RoutedEventArgs());
    }

    /// <summary>Copies the last answer to the clipboard (AI-4). The island's
    /// own clipboard poll would otherwise re-capture it into history, so the
    /// payload suppression token is armed first. Terminal service suffixes
    /// are stripped end-anchored; the button briefly confirms or reports failure.</summary>
    private async void AiCopyAnswer_Click(object sender, RoutedEventArgs e)
    {
        string text = _aiLastAnswerText;
        const string stopSuffix = "\n[остановлено]";
        if (text.EndsWith(stopSuffix, StringComparison.Ordinal))
        {
            text = text[..^stopSuffix.Length];
        }

        int errorMark = text.LastIndexOf("\n[ошибка:", StringComparison.Ordinal);
        if (errorMark >= 0 && text.EndsWith("]", StringComparison.Ordinal))
        {
            text = text[..errorMark];
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            AiAnswer.Text = "Сначала задайте вопрос и дождитесь ответа.";
            return;
        }

        try
        {
            _ownText = text; // consumed by the next text poll (payload suppression)
            Clipboard.SetText(text);
            FileLogger.Write($"ai answer copied ({text.Length} chars)");
        }
        catch (Exception ex)
        {
            if (_ownText == text)
            {
                _ownText = null; // never wedge suppression on a failed copy
            }

            FileLogger.Write($"ai answer copy failed: {ex.Message}");
            await ShowAiCopyFeedbackAsync("Не удалось скопировать");
            return;
        }

        await ShowAiCopyFeedbackAsync("Скопировано");
    }

    private async Task ShowAiCopyFeedbackAsync(string label)
    {
        int generation = ++_aiCopyFeedbackGeneration;
        AiCopyButton.Content = label;
        await Task.Delay(1500);
        if (generation == _aiCopyFeedbackGeneration)
        {
            AiCopyButton.Content = "Копировать ответ";
        }
    }

    // ---------------------------------------------------------------- launcher

    // LAU-3: keyboard selection index into the CURRENT LauncherResults rows
    // (session-only, never persisted; reset on query change, clamped on use).
    private int _launcherSelectedIndex;

    private void RefreshLauncherUi(string query)
    {
        LauncherResults.Children.Clear();
        var items = _launcherModule.Service.GetItems();
        var results = LauncherSearch.Search(query, items, _settings.PinnedAppIds, _settings.LauncherRecentsList, DateTimeOffset.Now, maxResults: 8);
        if (results.Count == 0)
        {
            LauncherResults.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(query) ? "Начните вводить название приложения." : "Ничего не найдено.",
                Style = (Style)FindResource("Text.Secondary"),
                Margin = new Thickness(2, 4, 0, 0),
            });
            return;
        }

        _launcherSelectedIndex = LauncherSelection.Clamp(_launcherSelectedIndex, results.Count);
        for (int i = 0; i < results.Count; i++)
        {
            var row = BuildLauncherRow(results[i], i);
            LauncherResults.Children.Add(row);
        }

        ApplyLauncherSelectionHighlight();
    }

    /// <summary>LAU-3: highlighted row = CardBgBrush via resource REFERENCE
    /// (not a FindResource snapshot — NOTIF-6 lesson: snapshots freeze the
    /// old theme). Rows are rebuilt on every query/pin change and re-clamped.</summary>
    private void ApplyLauncherSelectionHighlight()
    {
        // Button-ordinal enumeration (review): the raw Children index and the
        // OfType<Button> ordinal used by Enter must never diverge.
        int ordinal = 0;
        foreach (var child in LauncherResults.Children)
        {
            if (child is not Button row) continue;
            if (ordinal == _launcherSelectedIndex)
            {
                row.SetResourceReference(BackgroundProperty, "CardBgBrush");
            }
            else
            {
                row.Background = Brushes.Transparent;
            }

            ordinal++;
        }
    }

    /// <summary>LAU-3 review: after a pin toggle rebuilds (and re-sorts) the
    /// rows, selection follows the APP, not the stale position.</summary>
    private void SelectLauncherById(string id)
    {
        int ordinal = 0;
        foreach (var child in LauncherResults.Children)
        {
            if (child is not Button row) continue;
            if (row.Tag is string tag && tag == id)
            {
                SetLauncherSelected(ordinal);
                return;
            }

            ordinal++;
        }
    }

    /// <summary>LAU-3: moves the keyboard selection (arrows/hover) and
    /// repaints the highlight in place — no full results rebuild.</summary>
    private void SetLauncherSelected(int index)
    {
        int count = LauncherResults.Children.OfType<Button>().Count();
        _launcherSelectedIndex = LauncherSelection.Clamp(index, count);
        ApplyLauncherSelectionHighlight();
    }

    private UIElement BuildLauncherRow(LaunchItem item, int rowIndex)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        var tile = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("ChipBgBrush"),
            Child = new TextBlock
            {
                Text = InitialOf(item.Name),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)FindResource("Text.Body"),
                FontWeight = FontWeights.SemiBold,
            },
        };
        var label = new TextBlock
        {
            Text = item.Name,
            Style = (Style)FindResource("Text.Body"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 268,
        };
        panel.Children.Add(tile);
        panel.Children.Add(label);

        // LAU-2: explicit pin toggle (pins are no longer a side effect of
        // launching). Nested-button pattern mirrors clipboard rows.
        bool isPinned = _settings.PinnedAppIds.Contains(item.Id);
        var pinButton = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Width = 24,
            Height = 24,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = isPinned ? "Открепить" : "Закрепить",
            Content = new WpfPath
            {
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform,
                Stroke = (Brush)FindResource(isPinned ? "AccentBrush" : "TextTertiaryBrush"),
                StrokeThickness = 1.6,
                Data = (Geometry)FindResource("Icon.Pin"),
            },
        };
        pinButton.Click += (_, e) =>
        {
            e.Handled = true; // LAU-2 review: pinning must not bubble into the row's launch
            if (_settings.PinnedAppIds.Contains(item.Id))
            {
                _settings.PinnedAppIds.Remove(item.Id);
            }
            else
            {
                _settings.PinnedAppIds.Insert(0, item.Id);
                _settings.PinnedAppIds = _settings.PinnedAppIds.Take(LauncherRecents.MaxTracked).ToList();
            }

            _settingsStore.Save(_settings);
            RefreshLauncherUi(SearchBox.Text);
            SelectLauncherById(item.Id); // LAU-3 review: selection follows the app across the re-sort
        };
        panel.Children.Add(pinButton);

        var button = new Button
        {
            Content = panel,
            Tag = item.Id, // LAU-3 review: identity for selection-follows-app
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 4, 6, 4),
            Cursor = Cursors.Hand,
            Focusable = false,
        };
        // LAU-3: hovering a row makes it the keyboard selection, so Enter
        // launches what the eye is on (mouse and keyboard agree).
        button.MouseEnter += (_, _) => SetLauncherSelected(rowIndex);
        button.Click += (_, _) =>
        {
            if (_launcherModule.Service.Launch(item))
            {
                // LAU-2: record in launch history (separate from explicit
                // pins — launching no longer forces an app into PinnedAppIds).
                _settings.LauncherRecentsList = LauncherRecents.Record(
                    _settings.LauncherRecentsList, item.Id, DateTimeOffset.Now).ToList();
                _settingsStore.Save(_settings);
                SetState(IslandState.Idle);
            }
        };
        return button;
    }

    private static string InitialOf(string name) =>
        string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (LauncherResults is null) return; // during InitializeComponent
        _launcherSelectedIndex = 0; // LAU-3: a new query starts at the top hit
        RefreshLauncherUi(SearchBox.Text);
    }

    // LAU-3 review (live-diagnosed): Preview (tunnel) instead of KeyDown —
    // the TextBox class handler marks Up/Down handled (line-move semantics)
    // BEFORE instance KeyDown handlers in the bubble phase, so arrows would
    // never reach us. In Preview we intercept first and mark handled.
    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // LAU-3 review: modified chords (Ctrl/Shift+arrows = text selection,
        // Ctrl+Enter, ...) belong to the TextBox, not the selection/launch.
        if (Keyboard.Modifiers != ModifierKeys.None) return;

        int rowCount = LauncherResults.Children.OfType<Button>().Count();
        if (e.Key == Key.Down && rowCount > 0)
        {
            SetLauncherSelected(LauncherSelection.Move(_launcherSelectedIndex, +1, rowCount));
            e.Handled = true;
        }
        else if (e.Key == Key.Up && rowCount > 0)
        {
            SetLauncherSelected(LauncherSelection.Move(_launcherSelectedIndex, -1, rowCount));
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && rowCount > 0)
        {
            // LAU-3: Enter launches the SELECTED row (previously always row 0).
            int index = LauncherSelection.Clamp(_launcherSelectedIndex, rowCount);
            var rows = LauncherResults.Children.OfType<Button>().ToList();
            if (index < rows.Count)
            {
                rows[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SetKeyboardInteractive(false);
            SetState(IslandState.Idle);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- clipboard

    private int _clipboardShown = 8;

    private void ClipboardFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _clipboardShown = 8; // a new query starts from the first page
        _clipboardSelectedIndex = 0; // CLIP-12: selection restarts at the top hit
        RefreshClipboardUi();
    }

    // CLIP-12: keyboard selection over the FILTERED clipboard list (index in
    // filtered order; only _clipboardShown rows are rendered, Down pulls the
    // next page in at the boundary). Session-only, never persisted.
    private int _clipboardSelectedIndex;

    private int ClipboardFilteredCount()
    {
        string query = ClipboardFilterBox?.Text ?? string.Empty;
        return _clipboardModule.History.Filter(query).Count;
    }

    private void ApplyClipboardSelectionHighlight()
    {
        int ordinal = 0;
        foreach (var child in ClipboardList.Children)
        {
            if (child is not Button row) continue;
            if (ordinal == _clipboardSelectedIndex)
            {
                row.SetResourceReference(BackgroundProperty, "CardBgBrush");
            }
            else
            {
                row.Background = Brushes.Transparent;
            }

            ordinal++;
        }
    }

    private void SetClipboardSelected(int filteredIndex)
    {
        int total = ClipboardFilteredCount();
        _clipboardSelectedIndex = LauncherSelection.Clamp(filteredIndex, total);
        if (_clipboardSelectedIndex >= _clipboardShown && total > _clipboardShown)
        {
            // Stepped past the rendered page: grow by a PAGE (review perf:
            // +1/step rebuilt everything — incl. image thumbnail decodes —
            // on every key repeat). Rows rebuild in RefreshClipboardUi.
            _clipboardShown = Math.Min(total, _clipboardShown + 8);
            RefreshClipboardUi();
            return;
        }

        ApplyClipboardSelectionHighlight();
        ScrollClipboardSelectionIntoView();
    }

    /// <summary>CLIP-12 review: the selected row must be VISIBLE — with the
    /// list taller than its 430px viewport, arrowing far down (or a pin
    /// re-sort) could highlight a row below the fold and Enter would copy
    /// something unseen. BringIntoView is a no-op when already visible.</summary>
    private void ScrollClipboardSelectionIntoView()
    {
        int ordinal = 0;
        foreach (var child in ClipboardList.Children)
        {
            if (child is not Button row) continue;
            if (ordinal == _clipboardSelectedIndex)
            {
                row.BringIntoView();
                return;
            }

            ordinal++;
        }
    }

    /// <summary>CLIP-12 review parity with LAU-3: after a pin toggle re-sorts
    /// the filtered list, selection follows the ENTRY, not the stale index.</summary>
    private void SelectClipboardById(Guid id)
    {
        string query = ClipboardFilterBox?.Text ?? string.Empty;
        var entries = _clipboardModule.History.Filter(query);
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Id == id)
            {
                SetClipboardSelected(i);
                return;
            }
        }
    }

    /// <summary>CLIP-12: arrows/Enter in the filter box. Preview (tunnel)
    /// phase + modifier guard, for the same reasons as the launcher search
    /// (LAU-3): TextBox class handler eats arrows in the bubble phase, and
    /// modified chords belong to the text box.</summary>
    private void ClipboardFilter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        int total = ClipboardFilteredCount();
        if (e.Key == Key.Down && total > 0)
        {
            SetClipboardSelected(LauncherSelection.Move(_clipboardSelectedIndex, +1, total));
            e.Handled = true;
        }
        else if (e.Key == Key.Up && total > 0)
        {
            SetClipboardSelected(LauncherSelection.Move(_clipboardSelectedIndex, -1, total));
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && total > 0)
        {
            int index = LauncherSelection.Clamp(_clipboardSelectedIndex, total);
            string query = ClipboardFilterBox?.Text ?? string.Empty;
            var entries = _clipboardModule.History.Filter(query);
            if (index < entries.Count)
            {
                // Same path as a row click: copy + collapse on success.
                if (TryCopyEntryToClipboard(entries[index]))
                {
                    SetState(IslandState.Idle);
                }
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            // CLIP-12 review: parity with the launcher search — Escape leaves
            // keyboard-interactive mode and collapses instead of no-op'ing.
            SetKeyboardInteractive(false);
            SetState(IslandState.Idle);
            e.Handled = true;
        }
    }

    private void ClipboardMore_Click(object sender, RoutedEventArgs e)
    {
        _clipboardShown += 8;
        RefreshClipboardUi();
    }

    /// <summary>A fresh copy should be visible at once: a stale filter must not
    /// hide the very entry just captured. Returns true when a filter was
    /// actually cleared (TextChanged then already reset pagination + refreshed,
    /// so callers must not refresh again); with no filter active nothing is
    /// touched, so an expanded page survives repeated poll ticks.</summary>
    private bool ResetClipboardFilterIfSet()
    {
        if (!string.IsNullOrWhiteSpace(ClipboardFilterBox?.Text))
        {
            ClipboardFilterBox.Text = string.Empty; // fires TextChanged -> page reset + refresh
            return true;
        }

        return false;
    }

    private void RefreshClipboardUi()
    {
        ClipboardList.Children.Clear();
        // CLIP-10: storage usage line; hidden (empty) when history is empty
        // or the aggregate query failed — never a fabricated number.
        var (clipBytes, clipCount) = _clipboardModule.Storage.GetClipboardStorage();
        ClipboardStorage.Text = ClipboardStorageFormatter.FormatLine(clipBytes, clipCount);
        var history = _clipboardModule.History;
        string query = ClipboardFilterBox?.Text ?? string.Empty;
        var entries = history.Filter(query);
        ClipboardEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClipboardEmpty.Text = history.Entries.Count == 0
            ? "История пуста. Скопируйте текст или изображение — оно появится здесь."
            : "Ничего не найдено по запросу.";

        int rendered = Math.Min(entries.Count, _clipboardShown);
        _clipboardSelectedIndex = LauncherSelection.Clamp(_clipboardSelectedIndex, entries.Count);
        DateTimeOffset now = DateTimeOffset.Now; // CLIP-6: one clock per render, like PER-2
        for (int i = 0; i < rendered; i++)
        {
            ClipboardList.Children.Add(BuildClipboardRow(entries[i], now, i));
        }

        ApplyClipboardSelectionHighlight();

        ClipboardMoreButton.Visibility = entries.Count > rendered ? Visibility.Visible : Visibility.Collapsed;
        if (entries.Count > rendered)
        {
            ClipboardMoreButton.Content = $"Показать ещё ({entries.Count - rendered})";
        }
    }

    private UIElement BuildClipboardRow(ClipboardEntry entry, DateTimeOffset now, int rowIndex)
    {
        UIElement content;
        if (entry.Kind == ClipboardEntryKind.Image && entry.ImagePng is { Length: > 0 } png)
        {
            var thumb = new System.Windows.Controls.Image
            {
                Width = 44,
                Height = 30,
                Stretch = Stretch.UniformToFill,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            try
            {
                using var ms = new MemoryStream(png);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 88; // thumbnail only: a 4MB gradient can decode to ~96MB full-size
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                thumb.Source = bmp;
            }
            catch
            {
                thumb.Source = null; // broken blob: row still shows caption below
            }

            var caption = new TextBlock
            {
                // CLIP-6 (review): same relative-age semantics as text rows —
                // bare HH:mm couldn't tell yesterday's image from today's.
                Text = $"Изображение · {ByteFormatter.Format((ulong)png.Length)} · {RelativeTime.Format(entry.CapturedAt, now)}",
                Style = (Style)FindResource("Text.Secondary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 240,
            };
            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            stack.Children.Add(thumb);
            stack.Children.Add(caption);
            content = stack;
        }
        else
        {
            // CLIP-6: text rows carry the capture age like image rows carry
            // size+time (image size itself shipped with CLIP-2). The age is
            // a SEPARATE, non-trimming element next to the preview — as a
            // suffix on the same TextBlock it would be eaten by the
            // ellipsis whenever the preview itself is long.
            string preview = entry.Text.Replace("\r", " ").Replace("\n", " ");
            if (preview.Length > 64) preview = preview[..64] + "…";
            var textGrid = new Grid();
            textGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            textGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var previewBlock = new TextBlock
            {
                Text = preview,
                Style = (Style)FindResource("Text.Secondary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var ageBlock = new TextBlock
            {
                Text = RelativeTime.Format(entry.CapturedAt, now),
                Style = (Style)FindResource("Text.Secondary"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(previewBlock, 0);
            Grid.SetColumn(ageBlock, 1);
            textGrid.Children.Add(previewBlock);
            textGrid.Children.Add(ageBlock);
            content = textGrid;
        }

        var text = content;

        var pinButton = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Width = 24,
            Height = 24,
            ToolTip = entry.IsPinned ? "Открепить" : "Закрепить",
            Content = new WpfPath
            {
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform,
                Stroke = entry.IsPinned ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("TextTertiaryBrush"),
                StrokeThickness = 1.6,
                Data = (Geometry)FindResource("Icon.Pin"),
            },
        };
        pinButton.Click += (_, e) =>
        {
            e.Handled = true; // pinning must not copy+collapse via the outer row (CLIP-7)
            _clipboardModule.History.TogglePin(entry.Id);
            _clipboardModule.Save();
            RefreshClipboardUi();
            SelectClipboardById(entry.Id); // CLIP-12: selection follows the entry across the re-sort
        };

        // CLIP-7: re-copy without leaving the page (the row click itself
        // copies AND collapses to Idle). Handled=true is mandatory or the
        // click bubbles into the outer row button (LAU-2 review lesson).
        var copyAgainButton = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "Копировать ещё раз",
            Content = new WpfPath
            {
                Width = 11,
                Height = 11,
                Stretch = Stretch.Uniform,
                Stroke = (Brush)FindResource("TextTertiaryBrush"),
                StrokeThickness = 1.6,
                Data = (Geometry)FindResource("Icon.Copy"),
            },
        };
        copyAgainButton.Click += (_, e) =>
        {
            e.Handled = true;
            _ = TryCopyEntryToClipboard(entry);
        };

        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(copyAgainButton, 1);
        Grid.SetColumn(pinButton, 2);
        panel.Children.Add(text);
        panel.Children.Add(copyAgainButton);
        panel.Children.Add(pinButton);

        var button = new Button
        {
            Content = panel,
            Tag = entry.Id, // CLIP-12: row identity (diagnostics; SelectClipboardById resolves via filtered order)
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 5, 6, 5),
            Cursor = Cursors.Hand,
            Focusable = false,
        };
        // CLIP-12: hover selects (mouse and keyboard agree, like LAU-3).
        button.MouseEnter += (_, _) => SetClipboardSelected(rowIndex);
        button.Click += (_, _) =>
        {
            if (TryCopyEntryToClipboard(entry))
            {
                SetState(IslandState.Idle);
            }
        };
        return button;
    }

    /// <summary>Writes the entry back to the OS clipboard with own-write
    /// suppression armed (CLIP-7: shared by the row click, which then
    /// collapses, and the copy-again button, which stays). False on
    /// failure — suppression is always disarmed so a failed write can
    /// never wedge recapture.</summary>
    private bool TryCopyEntryToClipboard(ClipboardEntry entry)
    {
        try
        {
            if (entry.Kind == ClipboardEntryKind.Image && entry.ImagePng is { Length: > 0 } png)
            {
                _ownImageHash = entry.ContentHash
                    ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
                using var ms = new MemoryStream(png);
                var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Clipboard.SetImage(decoder.Frames[0]);
                _lastClipboardSequence = ClipboardSequence.Get(); // our own write: don't recapture
            }
            else
            {
                _ownText = entry.Text;
                Clipboard.SetText(entry.Text);
            }

            return true;
        }
        catch (Exception ex)
        {
            _ownText = null;
            _ownImageHash = null;
            FileLogger.Write($"clipboard restore failed: {ex.Message}");
            return false;
        }
    }

    private void ClearClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        // CLIP-11 (review of NOTIF-2 parity): persist the pinned survivors
        // FIRST (UpsertClipboard deletes rows no longer present, in one
        // transaction). Only on commit do we drop unpinned from memory —
        // a failed write must not silently resurrect cleared entries at
        // restart while the UI claimed they were gone.
        var survivors = _clipboardModule.History.Entries.Where(en => en.IsPinned).ToList();
        if (!_clipboardModule.Storage.UpsertClipboard(survivors))
        {
            FileLogger.Write("clipboard clear failed; history left unchanged");
            RefreshClipboardUi();
            ClipboardEmpty.Text = "Не удалось очистить историю (см. лог).";
            ClipboardEmpty.Visibility = Visibility.Visible;
            return;
        }

        _clipboardModule.History.ClearUnpinned();
        RefreshClipboardUi();
    }

    // ---------------------------------------------------------------- notifications

    public void PushNotification(string title, string body, NotificationPriority priority = NotificationPriority.Normal, bool persist = true)
    {
        var notification = new IslandNotification(title, body, priority);
        _notificationsModule.Items.Insert(0, notification);
        if (persist)
        {
            Db.AppendNotification(notification);
        }
        if (_notificationsModule.Items.Count > 30)
        {
            _notificationsModule.Items.RemoveAt(_notificationsModule.Items.Count - 1);
        }

        Dispatcher.InvokeAsync(() =>
        {
            // NOTIF-4: a persisted entry is unread unless the center page is
            // being viewed right now (expanded on NotificationsCard) —
            // ShowPage/SetState reset the counter then. Transient
            // (persist:false) hints never count, and the counter is capped
            // at the visible list size so entries evicted by the 30-cap
            // cannot inflate the badge past what the center actually holds.
            bool viewingCenter = _state == IslandState.Expanded && _currentPage == "NotificationsCard";
            if (persist && !viewingCenter)
            {
                _unreadNotifications = Math.Min(_unreadNotifications + 1, _notificationsModule.Items.Count);
            }

            RefreshNotificationBadge();
            RefreshNotificationUi();
            if (!EffectiveDoNotDisturb && priority != NotificationPriority.Low
                && _state is IslandState.Idle or IslandState.Hover or IslandState.Focus)
            {
                NotifTitle.Text = title;
                NotifBody.Text = body;
                SetState(IslandState.Notification);
            }
        });
    }

    // NOTIF-7: × glyph for row dismiss. SetResourceReference (not a
    // FindResource snapshot) so the stroke repaints on theme switch —
    // same defect class as the NOTIF-6 priority dot.
    private WpfPath CreateDismissIconPath()
    {
        var path = new WpfPath
        {
            Width = 10,
            Height = 10,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.8,
            Data = (Geometry)FindResource("Icon.Close"),
        };
        path.SetResourceReference(WpfPath.StrokeProperty, "TextTertiaryBrush");
        return path;
    }

    /// <summary>NOTIF-7: dismisses one notification — DB first (same contract
    /// as clear-all), memory only on committed success. A transient
    /// (never-persisted) item deletes zero DB rows and still succeeds.
    /// The unread counter needs no adjustment here: dismissing is only
    /// possible while viewing the center, which already reset it to 0
    /// (NOTIF-4) — review catch, the decrement was dead code.</summary>
    private void NotificationDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        if (sender is not Button { Tag: IslandNotification item })
        {
            return;
        }

        if (!Db.DeleteNotification(item))
        {
            FileLogger.Write("notification dismiss failed; list left unchanged");
            RefreshNotificationUi();
            NotificationEmpty.Text = "Не удалось убрать (см. лог).";
            NotificationEmpty.Visibility = Visibility.Visible;
            return;
        }

        _notificationsModule.Remove(item);
        RefreshNotificationUi();
    }

    /// <summary>Clears the notification center (NOTIF-2): DB first, memory only
    /// on committed success. On failure the in-memory list is left untouched —
    /// it already matches the DB for persisted items, and a reload could not
    /// distinguish "DB empty" from "DB unreachable" anyway (review fix).</summary>
    private void ClearNotifications_Click(object sender, RoutedEventArgs e)
    {
        if (!Db.ClearNotifications())
        {
            FileLogger.Write("notifications clear failed; list left unchanged");
            RefreshNotificationUi();
            NotificationEmpty.Text = "Не удалось очистить (см. лог).";
            NotificationEmpty.Visibility = Visibility.Visible;
            return;
        }

        _notificationsModule.Items.Clear();
        _notificationsShown = 5;
        _unreadNotifications = 0;
        RefreshNotificationBadge();
        RefreshNotificationUi();
    }

    private int _notificationsShown = 5;

    // NOTIF-5: session-only view filter for the center (never persisted;
    // the center always opens on "all").
    private NotificationFilterKind _notificationFilter = NotificationFilterKind.All;

    private void NotificationFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        if (sender is Button { Tag: string tag }
            && Enum.TryParse<NotificationFilterKind>(tag, out var kind)
            && kind != _notificationFilter)
        {
            _notificationFilter = kind;
            _notificationsShown = 5;
            RefreshNotificationUi();
        }
    }

    // NOTIF-8: session-only text filter (never persisted, like the chips the
    // center opens unfiltered). A new query restarts pagination at the top.
    private void NotificationFilterText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NotificationFilterBox is null) return; // during InitializeComponent
        _notificationsShown = 5;
        RefreshNotificationUi();
    }

    private void NotificationFilterInput_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        SetKeyboardInteractive(true); // same activation path as AiInput/SearchBox
    }

    private void RefreshNotificationFilterChips()
    {
        foreach (Button button in NotificationFilterPanel.Children.OfType<Button>())
        {
            SetThemeButtonState(button, button.Tag as string == _notificationFilter.ToString());
        }
    }

    // NOTIF-4: session-only unread counter driving the badge on the
    // Notifications tab. Incremented in PushNotification while the center
    // page is closed; reset by ShowPage and by clear-all.
    private long _unreadNotifications;

    private const string NotificationsTabBaseLabel = "Уведомл.";

    private void RefreshNotificationBadge()
    {
        if (NotificationsTabButton is null)
        {
            return;
        }

        string badge = NotificationBadge.Format(_unreadNotifications);
        NotificationsTabButton.Content = badge.Length == 0
            ? NotificationsTabBaseLabel
            : $"{NotificationsTabBaseLabel} · {badge}";
    }

    private void NotificationsMore_Click(object sender, RoutedEventArgs e)
    {
        _notificationsShown += 5;
        RefreshNotificationUi();
    }

    private void RefreshNotificationUi()
    {
        NotificationList.Children.Clear();
        NotificationsClearButton.IsEnabled = _notificationsModule.Items.Count > 0;
        RefreshNotificationFilterChips();
        // NOTIF-5/8: pagination counts the FILTERED view (kind AND text);
        // clear-all stays global regardless of either filter.
        string query = NotificationFilterBox?.Text ?? string.Empty;
        var items = NotificationFilter.Apply(_notificationsModule.Items, _notificationFilter, query);
        NotificationEmpty.Text = _notificationsModule.Items.Count == 0
            ? "Нет уведомлений."
            : !string.IsNullOrWhiteSpace(query)
                ? "Ничего не найдено по запросу."
                : "Нет важных уведомлений.";
        NotificationEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int rendered = Math.Min(items.Count, _notificationsShown);
        DateTimeOffset now = DateTimeOffset.Now;
        foreach (var item in items.Take(rendered))
        {
            // NOTIF-6: priority marker dot in a fixed-width gutter so texts
            // stay aligned across rows. High=amber (attention, not error),
            // Normal=accent, Low=quiet tertiary. SetResourceReference (NOT
            // FindResource) so the fill re-resolves when ApplyTheme swaps the
            // theme dictionary or an accent preset changes — a direct brush
            // snapshot would keep the old theme's colors (review catch).
            var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(1, 5, 0, 0),
            };
            dot.SetResourceReference(Ellipse.FillProperty, item.Priority switch
            {
                NotificationPriority.High => "WarningBrush",
                NotificationPriority.Normal => "AccentBrush",
                NotificationPriority.Low => "TextTertiaryBrush",
                _ => "TextTertiaryBrush", // unseen future value: fail quiet
            });
            Grid.SetColumn(dot, 0);
            row.Children.Add(dot);
            var text = new TextBlock
            {
                // PER-2: relative age instead of a bare HH:mm — rows from
                // earlier days used to be indistinguishable from today's.
                Text = $"{RelativeTime.Format(item.Timestamp, now)}  {item.Title} — {item.Body}",
                Style = (Style)FindResource("Text.Secondary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            // NOTIF-7: per-row dismiss (×). IconButton fixes 28px — override to 18.
            var dismiss = new Button
            {
                Tag = item,
                Style = (Style)FindResource("IconButton"),
                Width = 18,
                Height = 18,
                ToolTip = "Убрать уведомление",
                Content = CreateDismissIconPath(),
            };
            dismiss.Click += NotificationDismiss_Click;
            Grid.SetColumn(dismiss, 2);
            row.Children.Add(dismiss);
            NotificationList.Children.Add(row);
        }

        NotificationsMoreButton.Visibility = items.Count > rendered ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count > rendered)
        {
            NotificationsMoreButton.Content = $"Показать ещё ({items.Count - rendered})";
        }
    }

    // ---------------------------------------------------------------- settings UI / theme

    private void LoadSettingsIntoUi()
    {
        _loadingSettings = true;
        try
        {
            OpacitySlider.Value = _settings.Opacity * 100;
            ScaleSlider.Value = _settings.Scale * 100;
            OpacityLabel.Text = $"{_settings.Opacity * 100:0}%";
            ScaleLabel.Text = $"{_settings.Scale:0.00}×";
            DndCheckBox.IsChecked = _settings.DoNotDisturb;
            DndScheduleCheckBox.IsChecked = _settings.DndScheduleEnabled;
            RefreshDndScheduleChips();
            EvaluateDndSchedule();
            AutoStartCheckBox.IsChecked = _settings.AutoStart;
            ClipboardCheckBox.IsChecked = _settings.ClipboardHistoryEnabled;
            FullscreenCheckBox.IsChecked = _settings.HideOnFullscreen;
            GamingSummaryCheckBox.IsChecked = _settings.GamingSessionSummaryMinutes > 0;
            DndDuringFullscreenCheckBox.IsChecked = _settings.DndDuringFullscreen;
            AutoCheckUpdatesCheckBox.IsChecked = _settings.AutoCheckUpdates;
            AutoRestartCheckBox.IsChecked = _settings.AutoRestartIsolatedModules;
            FollowMonitorCheckBox.IsChecked = _settings.FollowActiveMonitor;
            _isolatedHost.AutoRestartEnabled = _settings.AutoRestartIsolatedModules;
            CpuThresholdSlider.Value = _settings.CpuWarningThreshold;
            CpuThresholdLabel.Text = _settings.CpuWarningThreshold <= 0 ? "выкл" : $"{_settings.CpuWarningThreshold:0}%";
            AiBaseUrlBox.Text = _settings.AiBaseUrl;
            AiModelBox.Text = _settings.AiModel;
            RefreshAiKeyStatus();
            _ = RefreshAiModelsAsync(auto: true);
            UpdateChannelButtons();
            RefreshUpdUi();
            UpdateDndIcon();
            UpdateThemeButtons();
            RefreshAccentPresetChips();
            RefreshPageTabChips();
            RefreshMonitorUi();
            UpdateSettingsMeta();
            TrayMenuStateChanged?.Invoke(_settings.DoNotDisturb, _settings.FocusMode);
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void UpdateSettingsMeta()
    {
        try
        {
            var monitors = MonitorPlacement.GetMonitors(this);
            // PLACEMENT-1 review: footer must agree with the picker — show the
            // same sitting-monitor index (+ "(авто)" when following).
            string monitorText = monitors.Count > 0
                ? $"Монитор: {DisplayMonitorIndex(monitors.Count) + 1} из {monitors.Count}" +
                  (_settings.FollowActiveMonitor ? " (авто)" : string.Empty)
                : "Монитор: основной";
            string hotkeyText = _failedHotkeys.Count == 0
                ? "Хоткеи: OK"
                : $"Хоткеи заняты: {string.Join(", ", _failedHotkeys)}";
            var isolated = _isolatedHost.Records;
            string isolatedText = isolated.Count == 0
                ? string.Empty
                : $" · Изол.: {string.Join(", ", isolated.Select(r => $"{r.Manifest.Id}={r.Status}"))}";
            SettingsMeta.Text = $"{monitorText} · {hotkeyText} · v{AppVersionInfo.Current} · Модулей: {_registry.Modules.Count} (падает изолированно){isolatedText}";
        }
        catch
        {
            SettingsMeta.Text = $"v{AppVersionInfo.Current}";
        }
    }

    private void SaveSettings()
    {
        _settings = _settings.Sanitized();
        _settingsStore.Save(_settings);
        TrayMenuStateChanged?.Invoke(_settings.DoNotDisturb, _settings.FocusMode);
    }

    // SET-4: export current settings to a user-picked JSON file. The file
    // contains no secrets by construction (the AI key lives in DPAPI).
    private void SettingsExport_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var dialog = new SaveFileDialog
        {
            Title = "Экспорт настроек Nexus Island",
            Filter = "JSON-файлы (*.json)|*.json|Все файлы (*.*)|*.*",
            FileName = "nexus-settings.json",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, _settingsStore.ExportJson(_settings));
            SettingsTransferStatus.Text = "Настройки экспортированы.";
        }
        catch (Exception ex)
        {
            FileLogger.Write($"settings export failed: {ex.Message}");
            SettingsTransferStatus.Text = "Не удалось экспортировать (см. лог).";
        }
    }

    // SET-4: import settings from a user-picked file. Parse + Sanitize in
    // the store; on success persist, reload ALL controls, then re-apply
    // the side effects LoadSettingsIntoUi deliberately skips (its slider
    // handlers are _loadingSettings-gated): theme, opacity, scale, tabs.
    private void SettingsImport_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;

        var dialog = new OpenFileDialog
        {
            Title = "Импорт настроек Nexus Island",
            Filter = "JSON-файлы (*.json)|*.json|Все файлы (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // Size cap (review): a legit export is ~1 KB; refuse anything huge
        // before allocating it as a string on the UI thread.
        if (new FileInfo(dialog.FileName).Length > 1_000_000)
        {
            SettingsTransferStatus.Text = "Файл слишком большой для настроек — импорт отменён.";
            return;
        }

        IslandSettings? imported;
        try
        {
            imported = _settingsStore.ImportJson(File.ReadAllText(dialog.FileName));
        }
        catch (Exception ex)
        {
            FileLogger.Write($"settings import read failed: {ex.Message}");
            SettingsTransferStatus.Text = "Не удалось прочитать файл (см. лог).";
            return;
        }

        if (imported is null)
        {
            SettingsTransferStatus.Text = "Файл не является настройками Nexus Island — текущие сохранены.";
            return;
        }

        _settings = imported;
        SaveSettings();
        LoadSettingsIntoUi();
        ApplyTheme();
        Shell.Opacity = _settings.Opacity;
        ApplyScale();
        ApplyPageTabVisibility();
        // Critical review catch: LoadSettingsIntoUi only sets the AutoStart
        // checkbox (its handler is _loadingSettings-gated) — the HKCU Run
        // key was never synced on import, so the UI could claim autostart
        // that the registry did not have (or vice versa).
        try { AutoStartManager.SetEnabled(_settings.AutoStart); }
        catch (Exception ex) { FileLogger.Write($"autostart sync after import failed: {ex.Message}"); }

        // AI preset/history live outside LoadSettingsIntoUi (review): chips,
        // the history checkbox and the live conversation's system prompt.
        AiHistoryCheckBox.IsChecked = _settings.AiHistoryEnabled;
        RefreshAiPresetChips();
        _conversation?.SetPreset(AiPresets.ById(_settings.AiPresetId));

        // Isolated modules: refresh the list UI honestly. Hosts themselves
        // reconcile on next start (status text says so — no overclaim).
        RefreshIsolatedModulesUi();
        // DEV-7 review: the imported DevProjectPath takes effect at once —
        // the dev card must not keep showing the pre-import repository.
        _ = RefreshDevUiAsync();

        // WRK-4 review: imported pomodoro durations must reach the timer and
        // the Focus page controls (slider/label/chips) at once — otherwise the
        // page keeps showing and running the pre-import triple until restart.
        _pomoTimer.Stop();
        _pomodoro.PhaseCompleted -= NotifyPomoPhaseCompleted;
        _pomodoro = CreatePomodoroFromSettings();
        _pomodoro.PhaseCompleted += NotifyPomoPhaseCompleted;
        RefreshPomoPresetChips();
        RefreshPomoUi();
        SettingsTransferStatus.Text = "Настройки импортированы и применены (изолированные модули — со следующего запуска).";
    }

    // Shared by the scale slider and the SET-4 import path (review: the
    // import sequence previously duplicated this block verbatim — drift risk).
    private void ApplyScale()
    {
        var size = Sizes[_state == IslandState.Hidden ? IslandState.Idle : _state];
        Width = size.Width * _settings.Scale;
        Height = size.Height * _settings.Scale;
        Shell.CornerRadius = new CornerRadius(size.Radius * _settings.Scale);
        Reposition(animate: false, useCurrentSize: true);
    }

    private void ApplyTheme()
    {
        bool dark = _settings.Theme switch
        {
            IslandTheme.Dark => true,
            IslandTheme.Light => false,
            _ => IsWindowsDarkTheme(),
        };

        var merged = Resources.MergedDictionaries;
        string themePath = dark ? "DesignSystem/Dark.xaml" : "DesignSystem/Light.xaml";
        var baseUri = new Uri("pack://application:,,,/NexusIsland;component/" + themePath, UriKind.Absolute);
        var themeDict = new ResourceDictionary { Source = baseUri };
        // Replace any other theme dictionary in place, keeping Controls.xaml last.
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var candidate = merged[i];
            if (candidate.Source is not null
                && (candidate.Source.OriginalString.Contains("Dark.xaml") || candidate.Source.OriginalString.Contains("Light.xaml")))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Insert(0, themeDict);
        ApplyAccentPreset();
        // SRV-2: the dot's Fill came from FindResource snapshots of the old
        // theme — repaint from the new dictionary (same treatment as the
        // other snapshot-brush sites refreshed on accent/theme change).
        SetAiEndpointHealth(_aiEndpointReachable);
        // CUST-2 review: page-tab chips snapshot the accent brush too —
        // repaint them from the new theme (ApplyTheme also runs on load,
        // before LoadSettingsIntoUi builds chips the first time; the
        // panel exists by then and an empty rebuild is harmless).
        RefreshPageTabChips();
        RepaintMediaSessionChips();
        UpdateThemeButtons();
    }

    /// <summary>
    /// CUST-1: applies the selected accent preset as a small override
    /// dictionary that shadows the theme's AccentBrush. The default preset
    /// removes the override so the theme token stays the single source
    /// (per-theme accent: Dark #5E9BFF, Light #0A6CFF).
    /// </summary>
    private void ApplyAccentPreset()
    {
        var merged = Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (merged[i].Source is null && merged[i].Contains("AccentBrush"))
            {
                merged.RemoveAt(i);
            }
        }

        AccentPreset preset = AccentPresets.ById(_settings.AccentPresetId);
        if (string.Equals(preset.Id, AccentPresets.DefaultId, StringComparison.Ordinal))
        {
            return;
        }

        var accent = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(preset.ArgbHex);
        var frozenAccent = new System.Windows.Media.SolidColorBrush(accent);
        frozenAccent.Freeze();

        // Only AccentBrush is consumed today (every consumer uses
        // {DynamicResource AccentBrush}); theme dictionaries define
        // AccentHoverColor but nothing references it — no hover override.
        var overrides = new ResourceDictionary
        {
            { "AccentBrush", frozenAccent },
        };
        // WPF searches merged dictionaries in reverse order (last wins), so
        // the override must go LAST to shadow the theme's AccentBrush.
        merged.Add(overrides);
    }

    private static bool IsWindowsDarkTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i == 0;
        }
        catch
        {
            return true;
        }
    }

    private void UpdateThemeButtons()
    {
        SetThemeButtonState(ThemeAutoButton, _settings.Theme == IslandTheme.Auto);
        SetThemeButtonState(ThemeDarkButton, _settings.Theme == IslandTheme.Dark);
        SetThemeButtonState(ThemeLightButton, _settings.Theme == IslandTheme.Light);
    }

    private void SetThemeButtonState(Button button, bool active)
    {
        button.Background = active ? (Brush)FindResource("AccentBrush") : Brushes.Transparent;
        button.Foreground = active ? Brushes.White : (Brush)FindResource("TextPrimaryBrush");
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<IslandTheme>(tag, out var theme))
        {
            _settings.Theme = theme;
            SaveSettings();
            ApplyTheme();
        }
    }

    private void AccentPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
        {
            return;
        }

        _settings.AccentPresetId = AccentPresets.ById(id).Id;
        SaveSettings();
        ApplyAccentPreset();
        UpdateThemeButtons(); // active theme chip repaints with the new accent
        // FindResource snapshots (frozen brushes) do not re-resolve like
        // DynamicResource: repaint their owners explicitly.
        UpdateDndIcon();
        RefreshClipboardUi();
        RefreshLauncherUi(SearchBox.Text ?? string.Empty);
        RefreshAccentPresetChips();
        RefreshPageTabChips();
        RepaintMediaSessionChips();
    }

    private void RefreshAccentPresetChips()
    {
        AccentPresetPanel.Children.Clear();
        var style = TryFindResource("IconButton") as Style;
        foreach (AccentPreset preset in AccentPresets.All)
        {
            var chip = new Button
            {
                Content = preset.Name,
                Tag = preset.Id,
                Style = style,
                Width = double.NaN,
                MinWidth = 64,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 6),
            };
            if (string.Equals(preset.Id, _settings.AccentPresetId, StringComparison.OrdinalIgnoreCase))
            {
                chip.FontWeight = FontWeights.SemiBold;
                try
                {
                    // The default preset has no override: paint from the
                    // resolved theme accent so the chip matches Light theme too.
                    chip.Foreground = string.Equals(preset.Id, AccentPresets.DefaultId, StringComparison.Ordinal)
                        ? TryFindResource("AccentBrush") as Brush
                        : new System.Windows.Media.SolidColorBrush(
                            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(preset.ArgbHex));
                }
                catch
                {
                    // Hex is compile-time constant in Core; a parse failure must never break settings UI.
                }
            }

            chip.Click += AccentPreset_Click;
            AccentPresetPanel.Children.Add(chip);
        }
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || OpacityLabel is null) return;
        _settings.Opacity = e.NewValue / 100.0;
        OpacityLabel.Text = $"{e.NewValue:0}%";
        Shell.Opacity = _settings.Sanitized().Opacity;
        SaveSettings();
    }

    private void ScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || ScaleLabel is null) return;
        _settings.Scale = e.NewValue / 100.0;
        ScaleLabel.Text = $"{_settings.Scale:0.00}×";
        _settings = _settings.Sanitized();
        ApplyScale();
        SaveSettings();
    }

    /// <summary>MOD-2: rows for discovered isolated modules with enable/disable + restart.</summary>
    private void RefreshIsolatedModulesUi()
    {
        if (IsolatedModulesList is null) return;
        try
        {
            IsolatedModulesList.Children.Clear();
            var discovered = _isolatedHost.Discovered;
            IsolatedModulesEmpty.Visibility = discovered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var records = _isolatedHost.Records.ToDictionary(r => r.Manifest.Id);

            foreach (var (manifest, _) in discovered)
            {
                bool disabled = _settings.DisabledIsolatedModules.Contains(manifest.Id);
                records.TryGetValue(manifest.Id, out var record);
                string status = disabled ? "выкл" : record?.Status.ToString() ?? "—";

                var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new TextBlock
                {
                    Text = manifest.Name,
                    Style = (Style)FindResource("Text.Body"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 170,
                });
                label.Children.Add(new TextBlock
                {
                    Text = $"{manifest.Version} · {status}",
                    Style = (Style)FindResource("Text.Caption"),
                });

                var toggle = new Button
                {
                    Content = disabled ? "Вкл" : "Выкл",
                    Style = (Style)FindResource("IconButton"),
                    Width = 52,
                    Height = 26,
                    Foreground = (Brush)FindResource("AccentBrush"),
                    ToolTip = disabled ? "Включить модуль" : "Отключить модуль",
                };
                toggle.Click += async (_, _) => await ToggleIsolatedModuleAsync(manifest.Id, !disabled);

                var restart = new Button
                {
                    Content = "Старт",
                    Style = (Style)FindResource("IconButton"),
                    Width = 52,
                    Height = 26,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    ToolTip = "Перезапустить модуль",
                    IsEnabled = !disabled,
                };
                restart.Click += async (_, _) =>
                {
                    await _isolatedHost.RestartModuleAsync(manifest.Id);
                    RefreshIsolatedModulesUi();
                };

                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(label, 0);
                Grid.SetColumn(toggle, 1);
                Grid.SetColumn(restart, 2);
                row.Children.Add(label);
                row.Children.Add(toggle);
                row.Children.Add(restart);
                IsolatedModulesList.Children.Add(row);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"isolated modules UI refresh failed: {ex.Message}");
        }
    }

    private async Task ToggleIsolatedModuleAsync(string moduleId, bool enable)
    {
        if (enable)
        {
            _settings.DisabledIsolatedModules.Remove(moduleId);
            SaveSettings();
            RefreshIsolatedModulesUi();
            await _isolatedHost.StartModuleAsync(moduleId);
        }
        else
        {
            if (!_settings.DisabledIsolatedModules.Contains(moduleId))
            {
                _settings.DisabledIsolatedModules.Add(moduleId);
            }

            SaveSettings();
            _isolatedHost.StopModule(moduleId);
            RefreshIsolatedModulesUi();
        }

        UpdateSettingsMeta();
    }

    private void RefreshMonitorUi()
    {
        if (MonitorLabel is null) return;
        try
        {
            var monitors = MonitorPlacement.GetMonitors(this);
            int count = Math.Max(1, monitors.Count);
            // PLACEMENT-1 review: label shows where the island SITS (recorded
            // physical), not the probe target it will reach after collapse.
            int index = DisplayMonitorIndex(count);
            MonitorLabel.Text = $"{index + 1} / {count}";
            bool single = count <= 1;
            // Stepping while following would fight the active monitor — the
            // steppers are disabled then; unticking follow re-enables them.
            MonitorPrevButton.IsEnabled = !single && !_settings.FollowActiveMonitor;
            MonitorNextButton.IsEnabled = !single && !_settings.FollowActiveMonitor;
        }
        catch
        {
            MonitorLabel.Text = "1 / 1";
        }
    }

    private void MonitorPrevButton_Click(object sender, RoutedEventArgs e) => StepMonitor(-1);

    private void MonitorNextButton_Click(object sender, RoutedEventArgs e) => StepMonitor(1);

    private void StepMonitor(int delta)
    {
        // PLACEMENT-1: manual stepping is disabled while following (see
        // RefreshMonitorUi) — belt-and-braces for keyboard/programmatic hits.
        if (_settings.FollowActiveMonitor) return;
        try
        {
            var monitors = MonitorPlacement.GetMonitors(this);
            if (monitors.Count <= 1) return;
            // Normalize first: a stale index (5 with 2 monitors) must step from the
            // clamped value the user sees, not from the raw persisted one.
            int current = Math.Clamp(_settings.MonitorIndex, 0, monitors.Count - 1);
            int next = Math.Clamp(current + delta, 0, monitors.Count - 1);
            _settings.MonitorIndex = next; // persist normalization even when unchanged
            SaveSettings();
            RefreshMonitorUi();
            UpdateSettingsMeta();
            Reposition(animate: true, useCurrentSize: true);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"monitor step failed: {ex.Message}");
        }
    }

    // PLACEMENT-1: follow the active monitor. Off = island pinned to the
    // manual monitor. While Expanded the follow-move waits until collapse
    // (the panel must not slide from under the reader).
    private void FollowMonitorCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.FollowActiveMonitor = FollowMonitorCheckBox.IsChecked == true;
        SaveSettings();
        RefreshMonitorUi();
        if (_settings.FollowActiveMonitor)
        {
            EvaluateFollowMonitor();
        }
        else if (_state != IslandState.Expanded)
        {
            // Review: the checkbox normally lives on the open panel — never
            // glide it from under the reader. While Expanded, the return to
            // the manual monitor happens via SetState's instant anchor on
            // collapse (follow is off, so the anchor is the manual index).
            Reposition(animate: true, useCurrentSize: true);
        }
    }

    private void DndCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        SetDoNotDisturb(DndCheckBox.IsChecked == true);
    }

    // AUTO-1 schedule presets: (start minute, end minute) of day.
    private static readonly (int Start, int End)[] DndSchedulePresets =
    {
        (22 * 60, 8 * 60),
        (9 * 60, 18 * 60),
        (23 * 60, 7 * 60),
    };

    private void DndSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.DndScheduleEnabled = DndScheduleCheckBox.IsChecked == true;
        SaveSettings();
        EvaluateDndSchedule();
    }

    private void DndSchedulePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: (int start, int end) })
        {
            return;
        }

        _settings.DndStartMinutes = start;
        _settings.DndEndMinutes = end;
        _settings.DndScheduleEnabled = true;
        DndScheduleCheckBox.IsChecked = true;
        SaveSettings();
        RefreshDndScheduleChips();
        EvaluateDndSchedule();
        // Review minor (pre-existing): EvaluateDndSchedule early-returns
        // when the active flag is unchanged, which would leave the bell
        // tooltip showing the previous preset's end time. Repaint anyway.
        UpdateDndIcon();
    }

    private void RefreshDndScheduleChips()
    {
        DndSchedulePanel.Children.Clear();
        var style = TryFindResource("IconButton") as Style;
        var accent = TryFindResource("AccentBrush") as System.Windows.Media.Brush;
        foreach (var (start, end) in DndSchedulePresets)
        {
            var chip = new Button
            {
                Content = $"{DndSchedule.Format(start)}–{DndSchedule.Format(end)}",
                Tag = (start, end),
                Style = style,
                Width = double.NaN,
                MinWidth = 92,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 6, 4),
            };
            if (_settings.DndStartMinutes == start && _settings.DndEndMinutes == end)
            {
                chip.FontWeight = FontWeights.SemiBold;
                if (accent is not null)
                {
                    chip.Foreground = accent;
                }
            }

            chip.Click += DndSchedulePreset_Click;
            DndSchedulePanel.Children.Add(chip);
        }
    }

    private void AutoRestartCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.AutoRestartIsolatedModules = AutoRestartCheckBox.IsChecked == true;
        _isolatedHost.AutoRestartEnabled = _settings.AutoRestartIsolatedModules;
        SaveSettings();
    }

    private void FullscreenCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.HideOnFullscreen = FullscreenCheckBox.IsChecked == true;
        SaveSettings();
        if (!_settings.HideOnFullscreen && _hiddenByFullscreen)
        {
            _hiddenByFullscreen = false;
            Show();
            Win32.ApplyIslandStyle(this);
            Reposition(animate: false);
        }
    }

    private void DndDuringFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.DndDuringFullscreen = DndDuringFullscreenCheckBox.IsChecked == true;
        SaveSettings();
        // AUTO-2: repaint now — the effective source may have just changed
        // while a fullscreen app is running.
        UpdateDndIcon();
    }

    private void GamingSummaryCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        // GAM-3: checked = 10-minute minimum (the built-in threshold);
        // unchecked = summaries off (0). No slider — one honest preset.
        _settings.GamingSessionSummaryMinutes = GamingSummaryCheckBox.IsChecked == true ? 10 : 0;
        SaveSettings();
    }

    private void CpuThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || CpuThresholdLabel is null) return;
        _settings.CpuWarningThreshold = e.NewValue;
        CpuThresholdLabel.Text = e.NewValue <= 0 ? "выкл" : $"{e.NewValue:0}%";
        SaveSettings();
    }

    private void ClipboardCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.ClipboardHistoryEnabled = ClipboardCheckBox.IsChecked == true;
        SaveSettings();
    }

    private void AutoStartCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        bool enabled = AutoStartCheckBox.IsChecked == true;
        _settings.AutoStart = enabled;
        try { AutoStartManager.SetEnabled(enabled); }
        catch (Exception ex) { FileLogger.Write($"autostart toggle failed: {ex.Message}"); }
        SaveSettings();
    }

    private void UpdateDndIcon()
    {
        bool dnd = EffectiveDoNotDisturb;
        DndIcon.Data = (Geometry)FindResource(dnd ? "Icon.BellOff" : "Icon.Bell");
        DndIcon.Stroke = (Brush)FindResource(dnd ? "AccentBrush" : "TextSecondaryBrush");
        // Source priority in the tooltip: schedule (has an end time) →
        // fullscreen (transient) → manual → off.
        DndButton.ToolTip = _dndBySchedule
            ? $"Не беспокоить по расписанию до {DndSchedule.Format(_settings.DndEndMinutes)}"
            : _settings.DndDuringFullscreen && _fullscreenActive
                ? "Не беспокоить в полноэкранной игре"
                : _settings.DoNotDisturb ? "Не беспокоить включён" : "Не беспокоить";
        // A11Y-2: short spoken name follows the effective state (the tooltip
        // above carries the source detail for sighted users).
        AutomationProperties.SetName(DndButton, dnd ? "Не беспокоить включён" : "Не беспокоить");
    }

    // ---------------------------------------------------------------- header buttons / public API

    private void DndButton_Click(object sender, RoutedEventArgs e)
    {
        // The bell shows EFFECTIVE state (manual OR schedule). While the
        // schedule is the active source, flipping the invisible manual flag
        // would look like a dead button — explain the source instead; the
        // schedule itself is toggled in Settings.
        if (_dndBySchedule)
        {
            NotifTitle.Text = "Не беспокоить по расписанию";
            NotifBody.Text = $"Тихо до {DndSchedule.Format(_settings.DndEndMinutes)}. Расписание — в Настройках.";
            SetState(IslandState.Notification);
            return;
        }

        // AUTO-2: same dead-button trap as the schedule — the bell shows
        // effective state but the manual flag is not the active source.
        // (Review minor: when manual DND is ALSO on, say so — popups will
        // not return on fullscreen exit alone.)
        if (_settings.DndDuringFullscreen && _fullscreenActive)
        {
            NotifTitle.Text = "Не беспокоить в полноэкранной игре";
            NotifBody.Text = _settings.DoNotDisturb
                ? "Всплывающие уведомления выключены: полноэкранная игра и ручной режим. Настройки — в Настройках."
                : "Всплывающие уведомления выключены до выхода из полноэкранного режима. Настройка — в Настройках.";
            SetState(IslandState.Notification);
            return;
        }

        SetDoNotDisturb(!_settings.DoNotDisturb);
    }

    private void FocusButton_Click(object sender, RoutedEventArgs e) => SetFocusMode(!_settings.FocusMode);

    private void CollapseButton_Click(object sender, RoutedEventArgs e) => SetState(_settings.FocusMode ? IslandState.Focus : IslandState.Idle);

    // ---------------------------------------------------------------- updates (UPD-1)

    private static string ChannelName(UpdateChannel channel) => channel switch
    {
        UpdateChannel.Preview => "превью",
        UpdateChannel.Dev => "разработка",
        _ => "стабильная",
    };

    // UPD-3: single writer of the last-check line (page show, silent-check
    // finally, manual-check finally — RefreshUpdUi delegates here WITHOUT
    // being called from the manual path, which would clobber UpdStatus).
    private void RefreshUpdLastCheckLine()
    {
        UpdLastCheck.Text = UpdateCheckPolicy.FormatLastCheckedLine(
            _settings.LastUpdateCheckUnixSeconds, DateTimeOffset.Now);
    }

    private void RefreshUpdUi()
    {
        RefreshUpdLastCheckLine();
        UpdRollbackButton.Visibility = _updateService.HasBackup ? Visibility.Visible : Visibility.Collapsed;
        if (_updateService.HasStagedUpdate)
        {
            UpdApplyButton.Visibility = Visibility.Visible;
            UpdStatus.Text = $"Версия {_updateService.StagedVersion ?? "?"} готова: «Применить» перезапустит приложение.";
        }
        else
        {
            UpdApplyButton.Visibility = Visibility.Collapsed;
            UpdStatus.Text = $"Текущая версия {AppVersionInfo.Current} · канал: {ChannelName(_settings.UpdateChannel)}";
        }
    }

    private void UpdateChannelButtons()
    {
        SetThemeButtonState(UpdStableButton, _settings.UpdateChannel == UpdateChannel.Stable);
        SetThemeButtonState(UpdPreviewButton, _settings.UpdateChannel == UpdateChannel.Preview);
        SetThemeButtonState(UpdDevButton, _settings.UpdateChannel == UpdateChannel.Dev);
    }

    private void UpdateChannelButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<UpdateChannel>(tag, out var channel))
        {
            _settings.UpdateChannel = channel;
            SaveSettings();
            UpdateChannelButtons();
            RefreshUpdUi();
        }
    }

    private void AutoCheckUpdatesCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings)
        {
            return;
        }

        _settings.AutoCheckUpdates = AutoCheckUpdatesCheckBox.IsChecked == true;
        SaveSettings();
    }

    /// <summary>Stamps the last-check time (UPD-2) for BOTH the silent
    /// startup check and the manual button, so the cadence always reflects
    /// the most recent attempt regardless of who triggered it.</summary>
    private void RecordUpdateCheckAttempt()
    {
        _settings.LastUpdateCheckUnixSeconds = UpdateCheckPolicy.Stamp(DateTimeOffset.Now);
        SaveSettings();
    }

    private bool _autoUpdateCheckRunning;

    /// <summary>Silent startup check (UPD-2): manifest fetch only — never
    /// downloads or applies. A newer version becomes a persisted
    /// notification pointing at the Updates page; every failure is logged
    /// and swallowed (the island must come up regardless).</summary>
    private async Task RunAutoUpdateCheckAsync()
    {
        if (_autoUpdateCheckRunning
            || !UpdateCheckPolicy.IsDue(_settings.AutoCheckUpdates, false, _settings.LastUpdateCheckUnixSeconds, DateTimeOffset.Now))
        {
            return;
        }

        _autoUpdateCheckRunning = true;
        try
        {
            // No ConfigureAwait(false) here (or on the caller's side): the
            // continuation must return to the UI thread — PushNotification,
            // _autoUpdateCheckRunning and SaveSettings all assume it.
            UpdateManifest? manifest = await _updateService.CheckAsync(_settings.UpdateChannel);
            if (manifest is not null)
            {
                // Low priority on purpose (UPD-2 review): persisted + badge,
                // but never the transient popup — an ignored update must not
                // hijack the island every 3 days.
                PushNotification(
                    "Доступно обновление",
                    $"Версия {manifest.Version} (канал: {ChannelName(_settings.UpdateChannel)}). Откройте страницу «Обновления», чтобы скачать и применить.",
                    NotificationPriority.Low);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"auto update check failed: {ex.Message}");
        }
        finally
        {
            _autoUpdateCheckRunning = false;
            RecordUpdateCheckAttempt();
            RefreshUpdLastCheckLine();
        }
    }

    private async void UpdCheck_Click(object sender, RoutedEventArgs e)
    {
        UpdCheckButton.IsEnabled = false;
        UpdStatus.Text = "Проверка обновлений…";
        try
        {
            UpdateManifest? manifest = await _updateService.CheckAsync(_settings.UpdateChannel);
            if (manifest is null)
            {
                UpdStatus.Text = $"Актуальная версия {AppVersionInfo.Current} (канал: {ChannelName(_settings.UpdateChannel)}).";
                return;
            }

            UpdStatus.Text = $"Найдена версия {manifest.Version}. Скачивание…";
            string version = await _updateService.DownloadAndStageAsync(manifest);
            _stagedUpdateVersion = version;
            UpdApplyButton.Visibility = Visibility.Visible;
            UpdStatus.Text = $"Версия {version} скачана и проверена (SHA-256). «Применить» перезапустит приложение."
                + (string.IsNullOrWhiteSpace(manifest.Notes) ? string.Empty : " " + manifest.Notes);
        }
        catch (InvalidOperationException ex)
        {
            UpdStatus.Text = ex.Message;
        }
        catch (System.Net.Http.HttpRequestException)
        {
            UpdStatus.Text = "Не удалось связаться с сервером обновлений. Проверьте сеть и попробуйте ещё раз.";
        }
        catch (Exception ex)
        {
            FileLogger.Write($"update check failed: {ex.Message}");
            UpdStatus.Text = "Ошибка проверки обновлений. Подробности в логе.";
        }
        finally
        {
            UpdCheckButton.IsEnabled = true;
            RecordUpdateCheckAttempt();
            // UPD-3: the stamp just changed — show it immediately.
            RefreshUpdLastCheckLine();
        }
    }

    private void UpdApply_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string version = _stagedUpdateVersion ?? _updateService.StagedVersion ?? AppVersionInfo.Current;
            _updateService.ApplyStaged(version);
            FileLogger.Write($"update {version} applied; restarting");
            RestartAppForUpdate();
        }
        catch (Exception ex)
        {
            FileLogger.Write($"update apply failed: {ex.Message}");
            UpdStatus.Text = "Не удалось применить обновление. Подробности в логе.";
        }
    }

    private void UpdRollback_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _updateService.RestoreLatestBackup();
            _updateService.ClearPendingMarker();
            FileLogger.Write("update rollback applied; restarting");
            RestartAppForUpdate();
        }
        catch (Exception ex)
        {
            FileLogger.Write($"update rollback failed: {ex.Message}");
            UpdStatus.Text = "Не удалось выполнить откат. Подробности в логе.";
        }
    }

    /// <summary>
    /// Restarts via a detached helper that waits for THIS process to actually
    /// exit (mutex released, clean shutdown done) before starting the new
    /// instance — a fixed sleep races slow shutdowns and the new instance
    /// would bounce off the single-instance mutex.
    /// </summary>
    private void RestartAppForUpdate()
    {
        string exe = (Environment.ProcessPath ?? string.Empty).Replace("'", "''");
        int pid = Environment.ProcessId;
        string script = $"while (Get-Process -Id {pid} -ErrorAction SilentlyContinue) {{ Start-Sleep -Milliseconds 300 }}; Start-Process '{exe}'";
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -WindowStyle Hidden -Command \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Process.Start(psi);
        Application.Current.Shutdown();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e) => SetState(IslandState.Hidden);

    private void ExitButton_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    public void SetDoNotDisturb(bool enabled)
    {
        _settings.DoNotDisturb = enabled;
        DndCheckBox.IsChecked = enabled;
        UpdateDndIcon();
        SaveSettings();
    }

    public void SetFocusMode(bool enabled)
    {
        _settings.FocusMode = enabled;
        SaveSettings();
        if (enabled && _state is IslandState.Idle or IslandState.Hover or IslandState.Expanded)
        {
            SetState(IslandState.Focus);
        }
        else if (!enabled && _state == IslandState.Focus)
        {
            SetState(IslandState.Idle);
        }
    }

    // ---------------------------------------------------------------- system events (sleep / lock / display)

    private void SystemEventsPowerSubscribe()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void SystemEventsPowerUnsubscribe()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            Dispatcher.InvokeAsync(() =>
            {
                Win32.ApplyIslandStyle(this);
                Reposition(animate: false);
                _ = RefreshMediaAsync();
            });
        }
    }

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        // On unlock we deliberately do nothing fancy: timers kept running and
        // clipboard polling guards itself against the locked desktop.
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            Reposition(animate: false);
            RefreshMonitorUi(); // hot-plug/unplug must update the picker immediately
            UpdateSettingsMeta();
        });
    }
}

/// <summary>Small P/Invoke surface kept apart from Win32.cs statics.</summary>
internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
