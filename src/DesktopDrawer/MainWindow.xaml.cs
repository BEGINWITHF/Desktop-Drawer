using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Shapes = System.Windows.Shapes;
using System.Windows.Threading;
using DesktopDrawer.Helpers;
using DesktopDrawer.Interop;
using DesktopDrawer.Models;
using DesktopDrawer.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace DesktopDrawer;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly SettingsService _settingsService;
    private readonly AppSettings _settings;
    private readonly DesktopService _desktopService;
    private readonly IconService _iconService;
    private readonly ShellService _shellService;
    private readonly ShellContextMenuService _shellContextMenu = new();
    private readonly DesktopIconsService _desktopIconsService;
    private readonly StartupService _startupService;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _chromeTimer;
    private readonly DispatcherTimer _embedTimer;
    private readonly DispatcherTimer _desktopZOrderTimer;
    private readonly DispatcherTimer _wheelStepTimer;
    private readonly PageStepGate _wheelStepGate = new();
    private readonly SwipePageGesture _swipeGesture = new();
    private readonly TouchpadContactTracker _touchpadContacts = new();

    private List<DesktopItem> _allItems = [];
    private List<DesktopItem> _filteredItems = [];
    private List<PageSlice> _pages = [];
    private int _pagesCapacity;

    private int _pageIndex;
    private int _pageCount = 1;
    private int _columns = 8;
    private int _rows = 4;
    private double _iconSize = 66;
    private double _requestedIconSize = 72;
    private double _tileFontSize = 12.5;
    private double _tileNameHeight = 34;
    private double _tileWidth = 145;
    private double _tileHeight = 152;

    private string _searchText = string.Empty;
    private bool _isSearchFocused;
    private string _itemSummary = string.Empty;
    private string _currentPageLabel = string.Empty;
    private bool _showPageDots;
    private string _currentGroupText = string.Empty;
    private bool _showGroupBadge;

    private bool _initialized;
    private bool _hasLoadedOnce;
    private bool _refreshing;
    private bool _refreshQueued;
    private string? _queuedSelectPath;
    private bool _updatingPage;
    private bool _pagerUpdateSuspended;
    private bool _initializingSettings = true;
    private bool _syncingIconToggles;
    private bool _desktopIconsChanged;
    private bool _initialIconsHidden;
    private bool _cleanedUp;
    private bool _isExiting;
    private bool _settingsOpen;
    private bool _groupsOpen;
    private bool _trayHintShown;
    private bool _chromeVisible = true;
    private bool _iconsRestoredForTray;
    private bool _layoutEditing;
    private FrameworkElement? _dragElement;
    private Point _dragStartPoint;
    private Thickness _dragStartMargin;
    private readonly Dictionary<FrameworkElement, string> _chromeElements = new();
    private readonly Dictionary<FrameworkElement, (double Width, double Height)> _chromeDefaultSizes = new();
    private readonly Dictionary<FrameworkElement, Shapes.Rectangle> _layoutOutlines = new();
    private readonly Dictionary<FrameworkElement, List<(ResizeAxis Axis, Thumb Grip)>> _layoutGrips = new();
    private const double LayoutSnapDistance = 7;
    private Shapes.Line? _layoutGuideVertical;
    private Shapes.Line? _layoutGuideHorizontal;
    private FrameworkElement? _resizeElement;
    private ResizeAxis _resizeAxis;
    private Point _resizeStartMouse;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private bool _resizeBaselineSet;
    private bool _layoutNeedsSave;

    private const double ResizeGripSize = 14;

    private enum ResizeAxis
    {
        Horizontal,
        Vertical,
        Both
    }
    private bool _embeddedInDesktop;
    private int _embedAttempts;
    private GlobalShortcutHook? _shortcutHook;
    private HorizontalWheelHook? _horizontalWheelHook;
    private IntPtr _zOrderHook;
    private NativeMethods.WinEventDelegate? _zOrderCallback;
    private int _lastRaiseTick;

    /// <summary>
    /// Windows only composites per-pixel transparency for top-level windows, so
    /// the transparent build cannot also be a child of the desktop icon view.
    /// Going back to the embedded (opaque) desktop layer also requires the
    /// opaque window setup that used to live in MainWindow.xaml: AllowsTransparency
    /// off, a solid window background and a BackdropImage layer.
    /// </summary>
    private static readonly bool EmbedInDesktopLayer = false;
    private Point _lastCursorPosition;
    private DateTime _lastChromeActivity = DateTime.UtcNow;
    private DateTime _lastWatchdogCheck = DateTime.UtcNow;

    private static readonly TimeSpan ChromeIdleDelay = TimeSpan.FromSeconds(2.4);

    private DesktopItem? _renamingItem;
    private Point _dragStart;
    private DesktopItem? _dragCandidate;
    private bool _rubberBandActive;
    private Point _rubberBandOrigin;
    private bool _shellMenuPending;
    private Point _lastContextMenuPoint;
    private readonly List<ListBoxItem> _expandedContainers = [];
    private string _typeAhead = string.Empty;
    private DateTime _typeAheadTime;
    private CancellationTokenSource? _prefetchCts;
    private int _pageAnimationToken;
    private EventHandler? _slideFrameHandler;
    private int _slideFrames;
    private long _slideLastTick;
    private long _slideWorstTick;
    private long _lastPageChangeAt;
    private long _lastHorizontalInputAt;
    private TimeSpan _slideCpuStart;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _trayHideIconsItem;
    private WinForms.ToolStripMenuItem? _trayStartupItem;

    public MainWindow()
    {
        _settingsService = new SettingsService();
        _settings = _settingsService.Load();
        AppLog.Enabled = _settings.EnableLogging;
        I18n.Apply(_settings.Language);
        _settings.Language = I18n.Current;
        EnsureDefaultCustomGroups();
        _itemSummary = I18n.T("Summary.Reading");
        _currentPageLabel = I18n.T("Pager.OnePage");
        _desktopService = new DesktopService();
        _iconService = new IconService();
        _shellService = new ShellService();
        _desktopIconsService = new DesktopIconsService();
        _startupService = new StartupService();

        _initialIconsHidden = _desktopIconsService.AreHidden();
        IconWatchdog.Start();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += ToastTimer_Tick;
        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _resizeTimer.Tick += ResizeTimer_Tick;
        _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _chromeTimer.Tick += ChromeTimer_Tick;
        _embedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _embedTimer.Tick += EmbedTimer_Tick;
        _desktopZOrderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _desktopZOrderTimer.Tick += DesktopZOrderTimer_Tick;
        _wheelStepTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(PageStepGate.StepIntervalMilliseconds)
        };
        _wheelStepTimer.Tick += WheelStepTimer_Tick;
        _pageSwipeEndTimer.Tick += PageSwipeEndTimer_Tick;

        InitializeComponent();
        DataContext = this;

        BuildColorRows();
        ThemeService.Apply(_settings.Colors);
        ThemeService.ApplyFontScale(_settings.FontScale);
        ApplyWallpaperDim();

        PageList.RenderTransform = new TranslateTransform();
        PageList.SelectionChanged += (_, _) => RefreshSelectionPills();
        PageList.MouseLeave += (_, _) => UpdateHoverBox(null);
        DotsHost.SizeChanged += DotsHost_SizeChanged;
        ApplyDensity(_settings.Density);
        PageList.ContextMenu = BuildEmptyAreaMenu();
        UpdateSortLabel();
        CloseButton.ToolTip = I18n.T(_settings.CloseToTray ? "Header.CloseTray" : "Header.Close");
        InitializeChromeLayout();

        PreviewMouseDown += Window_PreviewMouseActivity;
        StateChanged += Window_StateChanged;
        LocationChanged += Window_LocationChanged;

        _desktopService.DesktopChanged += OnDesktopChanged;
        Application.Current.SessionEnding += OnSessionEnding;

        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left;
        Top = workArea.Top;
        Width = workArea.Width;
        Height = workArea.Height;
    }

    public ObservableCollection<DesktopItem> VisibleItems { get; } = [];
    public ObservableCollection<PageDot> PageDots { get; } = [];

    public int Columns
    {
        get => _columns;
        private set => SetField(ref _columns, value);
    }

    public int Rows
    {
        get => _rows;
        private set => SetField(ref _rows, value);
    }

    public double IconSize
    {
        get => _iconSize;
        private set => SetField(ref _iconSize, value);
    }

    public double TileFontSize
    {
        get => _tileFontSize;
        private set => SetField(ref _tileFontSize, value);
    }

    public double TileNameHeight
    {
        get => _tileNameHeight;
        private set => SetField(ref _tileNameHeight, value);
    }

    private Thickness _tileMargin = new(2);
    public Thickness TileMargin
    {
        get => _tileMargin;
        private set => SetField(ref _tileMargin, value);
    }

    private double FontScaleFactor => Math.Clamp(_settings.FontScale, 80, 140) / 100.0;

    public string SearchText
    {
        get => _searchText;
        set
        {
            string normalized = value ?? string.Empty;
            if (string.Equals(_searchText, normalized, StringComparison.Ordinal))
            {
                return;
            }

            SetField(ref _searchText, normalized);

            OnPropertyChanged(nameof(HasSearchText));

            if (_hasLoadedOnce)
            {
                RebuildFilteredItems();
                _pageIndex = 0;
                UpdatePage();
                PageList.UnselectAll();
            }
        }
    }

    public bool HasSearchText => !string.IsNullOrWhiteSpace(_searchText);

    /// <summary>True while the search field owns the keyboard focus.</summary>
    public bool IsSearchFocused
    {
        get => _isSearchFocused;
        private set => SetField(ref _isSearchFocused, value);
    }

    public string ItemSummary
    {
        get => _itemSummary;
        private set => SetField(ref _itemSummary, value);
    }

    public string CurrentPageLabel
    {
        get => _currentPageLabel;
        private set => SetField(ref _currentPageLabel, value);
    }

    public bool ShowPageDots
    {
        get => _showPageDots;
        private set => SetField(ref _showPageDots, value);
    }

    public string CurrentGroupText
    {
        get => _currentGroupText;
        private set => SetField(ref _currentGroupText, value);
    }

    public bool ShowGroupBadge
    {
        get => _showGroupBadge;
        private set => SetField(ref _showGroupBadge, value);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr handle = new WindowInteropHelper(this).Handle;
        long exStyle = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle).ToInt64();
        NativeMethods.SetWindowLongPtr(
            handle,
            NativeMethods.GwlExStyle,
            new IntPtr(exStyle | NativeMethods.WsExToolWindow));

        HwndSource.FromHwnd(handle)?.AddHook(WindowMessageHook);
        DarkMode.Enable(handle);

        // Transparency without a layered window: the DWM glass frame keeps the
        // window on the hardware rendering path. A layered window (the old
        // AllowsTransparency path) copies every frame through system memory with
        // GDI, which capped full-page animations at roughly 25 fps.
        if (HwndSource.FromHwnd(handle) is { } source)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        }

        var glass = new NativeMethods.Margins
        {
            Left = -1,
            Right = -1,
            Top = -1,
            Bottom = -1
        };

        NativeMethods.DwmExtendFrameIntoClientArea(handle, ref glass);

        // No fade/slide animation when "show desktop" hides and shows the drawer
        // again: the transition used to be visible as a few translucent frames.
        int disableTransitions = 1;
        NativeMethods.DwmSetWindowAttribute(
            handle,
            NativeMethods.DwmwaTransitionsForceDisabled,
            ref disableTransitions,
            sizeof(int));

        NativeMethods.DwmSetWindowAttribute(
            handle,
            NativeMethods.DwmwaExcludedFromPeek,
            ref disableTransitions,
            sizeof(int));

        // Owned by the desktop window: "show desktop" then leaves the drawer alone,
        // and Windows keeps owned windows above their owner automatically.
        IntPtr progman = NativeMethods.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlpHwndParent, progman);
        }

        _shortcutHook = new GlobalShortcutHook(handle, Dispatcher, ForwardWinChord);
        _shortcutHook.Install();

        // Horizontal touchpad paging is enabled on request. The precision
        // touchpad driver on this machine can still emit a rare feedback beep;
        // the page change is deferred and one swipe is capped to one page.
        _horizontalWheelHook = new HorizontalWheelHook(handle, Dispatcher, HandleHorizontalWheel);
        _horizontalWheelHook.Install();

        // Windows 11 can report real touchpad contacts through WM_POINTER.
        // When that works, a swipe is bounded by the actual finger down/up
        // instead of a pause in the wheel stream; paging still uses the wheel
        // deltas, so a touchpad without support keeps the old behaviour.
        _touchpadContacts.Register(handle);

        // Re-pin the drawer the moment the shell reorders windows ("show desktop",
        // app switches, WorkerW recreation) instead of waiting for the next tick.
        _zOrderCallback = OnZOrderChanged;
        _zOrderHook = NativeMethods.SetWinEventHook(
            NativeMethods.EventObjectReorder,
            NativeMethods.EventObjectReorder,
            IntPtr.Zero,
            _zOrderCallback,
            0,
            0,
            NativeMethods.WinEventOutOfContext | NativeMethods.WinEventSkipOwnProcess);
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmSysCommand = 0x0112;
        const int ScMinimize = 0xF020;
        const int WmSize = 0x0005;
        const int SizeMinimized = 1;

        if (message == WmSysCommand && (wParam.ToInt32() & 0xFFF0) == ScMinimize)
        {
            // The drawer is part of the desktop; it has no business being minimized.
            handled = true;
            return IntPtr.Zero;
        }

        if (message == WmSize && wParam.ToInt32() == SizeMinimized && !_isExiting && !_cleanedUp)
        {
            // "Show desktop" minimizes every window. Restore as early as possible so
            // no frame without the drawer is composed.
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (_isExiting || _cleanedUp || WindowState != WindowState.Minimized)
                {
                    return;
                }

                NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
                WindowState = WindowState.Normal;
                ApplyWorkAreaBounds();
                DesktopHost.RaiseAboveDesktop(hwnd);
            }));
        }

        // A touchpad contact starts or ends a swipe. The message is left for the
        // normal processing so the system still turns the pan into the wheel
        // stream that drives paging.
        if (_touchpadContacts.Track(message, wParam))
        {
            bool wasDown = _touchpadContacts.FingersDown;
            _swipeGesture.SetContact(_touchpadContacts.FingersDown, Environment.TickCount64);

            if (!wasDown && _touchpadContacts.FingersDown)
            {
                OnTouchpadContactsPressed();
            }
            else if (wasDown && !_touchpadContacts.FingersDown)
            {
                OnTouchpadContactsReleased();
            }
        }

        return IntPtr.Zero;
    }

    private void OnZOrderChanged(
        IntPtr hook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint thread,
        uint time)
    {
        if (_cleanedUp)
        {
            return;
        }

        int now = Environment.TickCount;
        if (now - _lastRaiseTick < 16)
        {
            return;
        }

        _lastRaiseTick = now;

        Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (_cleanedUp)
            {
                return;
            }

            DesktopHost.RaiseAboveDesktop(new WindowInteropHelper(this).Handle);
        }));
    }

    private void HandleHorizontalWheel(int delta, long timestamp)
    {
        _lastHorizontalInputAt = Environment.TickCount64;

        if (_cleanedUp || _pageCount <= 1 || _settingsOpen || _groupsOpen ||
            StyleOverlay.Visibility == Visibility.Visible)
        {
            return;
        }

        // Touchpads with contact tracking use the continuous preview. Without
        // contact messages the same preview runs with a quiet-period end, which
        // also keeps the inertia tail from starting a second gesture.
        if (_touchpadContacts.Available)
        {
            HandleTouchpadSwipeDelta(delta, timestamp);
            return;
        }

        int direction = _swipeGesture.Observe(delta, Environment.TickCount64);
        if (direction != 0)
        {
            GoToPage(_pageIndex + direction, lightweight: true);
        }
    }

    private void WheelStepTimer_Tick(object? sender, EventArgs e)
    {
        _wheelStepTimer.Stop();

        int direction = _wheelStepGate.Take(Environment.TickCount64);
        if (direction != 0)
        {
            GoToPage(_pageIndex - direction, lightweight: true);
        }

        ScheduleStepTail(_wheelStepGate, _wheelStepTimer);
    }

    /// <summary>
    /// Releases input that was buffered when a gesture stopped between two
    /// page steps, so a fast spin never loses its last queued pages.
    /// </summary>
    private static void ScheduleStepTail(PageStepGate gate, DispatcherTimer timer)
    {
        long delay = gate.NextStepDelay(Environment.TickCount64);
        timer.Stop();

        if (delay < 0)
        {
            return;
        }

        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delay));
        timer.Start();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyWorkAreaBounds();

        InitializeTray();

        if (_settings.StartWithWindows && !_startupService.IsEnabled())
        {
            if (!_startupService.SetEnabled(true))
            {
                _settings.StartWithWindows = false;
                SaveSettings();
            }
        }
        else if (_settings.StartWithWindows)
        {
            _startupService.EnsureRegistered();
        }

        _initializingSettings = true;
        SyncSettingsUi();
        _initializingSettings = false;
        UpdateDesktopIconsUi();

        if (_settings.HideIconsOnLaunch && !_desktopIconsService.AreHidden())
        {
            try
            {
                _desktopIconsService.SetHidden(true);
                _desktopIconsChanged = _desktopIconsService.AreHidden() != _initialIconsHidden;
                UpdateDesktopIconsUi();
            }
            catch (Exception ex)
            {
                AppLog.Write(ex, "Could not hide desktop icons on launch");
            }
        }

        UpdateLayout();
        ApplyChromeLayout();
        RecalculateGrid(force: true);
        await RefreshAsync();

        // Become part of the desktop itself instead of a floating window.
        if (EmbedInDesktopLayer)
        {
            StartDesktopEmbedding();
        }
        else
        {
            _desktopZOrderTimer.Start();
        }

        _initialized = true;
        _lastCursorPosition = Mouse.GetPosition(this);
        ShowChrome();
        _chromeTimer.Start();

        if (!EmbedInDesktopLayer)
        {
            DesktopHost.RaiseAboveDesktop(new WindowInteropHelper(this).Handle);
        }

        if (!_settings.HasLaunched)
        {
            _settings.HasLaunched = true;
            SaveSettings();
            ShowToast(I18n.T("Toast.MoveMouse"));
        }
    }

    private void DesktopZOrderTimer_Tick(object? sender, EventArgs e)
    {
        if (_cleanedUp || !IsVisible || WindowState != WindowState.Normal)
        {
            return;
        }

        try
        {
            // Keep the overlay at the bottom of the window stack: directly above the
            // desktop and below every application window, so it never covers software.
            DesktopHost.RaiseAboveDesktop(new WindowInteropHelper(this).Handle);
        }
        catch (Exception ex)
        {
            AppLog.Write(ex, "Could not keep the drawer above the desktop");
            _desktopZOrderTimer.Stop();
        }
    }

    private void StartDesktopEmbedding()
    {
        if (DesktopHost.TryEmbed(this))
        {
            _embeddedInDesktop = true;
            return;
        }

        // Explorer may not have created its desktop view yet right after sign-in.
        _embedTimer.Start();
    }

    private void EmbedTimer_Tick(object? sender, EventArgs e)
    {
        if (_cleanedUp || _embeddedInDesktop)
        {
            _embedTimer.Stop();
            return;
        }

        if (DesktopHost.TryEmbed(this))
        {
            _embeddedInDesktop = true;
            _embedTimer.Stop();
            return;
        }

        if (++_embedAttempts >= 20)
        {
            _embedTimer.Stop();
            AppLog.Write("Could not attach to the desktop; running as a normal window.");
        }
    }

    private void ApplyWorkAreaBounds()
    {
        Rect workArea = SystemParameters.WorkArea;
        WindowState = WindowState.Normal;
        Left = workArea.Left;
        Top = workArea.Top;
        Width = workArea.Width;
        Height = workArea.Height;
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        if (!_initialized || _cleanedUp)
        {
            return;
        }

        Rect workArea = SystemParameters.WorkArea;
        if (Math.Abs(Left - workArea.Left) > 0.5 || Math.Abs(Top - workArea.Top) > 0.5)
        {
            Left = workArea.Left;
            Top = workArea.Top;
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (!_initialized)
        {
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            ApplyWorkAreaBounds();
            return;
        }

        if (WindowState == WindowState.Minimized && !_isExiting && !_cleanedUp)
        {
            // "Show desktop" must not take the drawer away, so pop straight back.
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (!_isExiting && !_cleanedUp && WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                    ApplyWorkAreaBounds();
                }
            }));
        }
    }

    private void OnDesktopChanged(object? sender, EventArgs e)
    {
        if (_cleanedUp)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = RefreshAsync()));
    }

    private async Task RefreshAsync(bool resetPage = false, string? selectPath = null)
    {
        if (_cleanedUp)
        {
            return;
        }

        if (_refreshing)
        {
            _refreshQueued = true;
            _queuedSelectPath = selectPath ?? _queuedSelectPath;
            return;
        }

        _refreshing = true;

        try
        {
            var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!resetPage && selectPath is null)
            {
                foreach (DesktopItem item in PageList.SelectedItems.Cast<DesktopItem>())
                {
                    selectedPaths.Add(item.FullPath);
                }
            }

            List<DesktopItem> loaded = await Task.Run(() => _desktopService.Load(_settings.ShowHidden));
            var existing = _allItems.ToDictionary(item => item.FullPath, StringComparer.OrdinalIgnoreCase);
            var merged = new List<DesktopItem>(loaded.Count);

            foreach (DesktopItem item in loaded)
            {
                if (existing.TryGetValue(item.FullPath, out DesktopItem? current))
                {
                    current.UpdateFrom(item);
                    merged.Add(current);
                }
                else
                {
                    merged.Add(item);
                }
            }

            _allItems = merged;
            PruneManualOrder();
            PruneCustomGroups();
            _hasLoadedOnce = true;
            RebuildFilteredItems();

            if (resetPage)
            {
                _pageIndex = 0;
            }

            UpdatePage(restoreSelection: selectedPaths, selectPath: selectPath);
            UpdateTrayText();
            StartPrefetch();

            if (!_hasLoadedOnce)
            {
                PageList.Focus();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write(ex, "Desktop refresh failed");
            ShowToast(I18n.T("Toast.CouldNotReadDesktop"));
        }
        finally
        {
            _refreshing = false;

            if (_refreshQueued && !_cleanedUp)
            {
                _refreshQueued = false;
                string? queuedPath = _queuedSelectPath;
                _queuedSelectPath = null;
                _ = RefreshAsync(selectPath: queuedPath);
            }
        }
    }

    private void RebuildFilteredItems()
    {
        IEnumerable<DesktopItem> query = _allItems;

        if (HasSearchText)
        {
            string[] terms = _searchText.Split(
                [' ', '\t'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            query = query.Where(item => terms.All(term =>
                item.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.TypeLabel.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        var filtered = query.ToList();
        filtered.Sort(CompareItems);

        if (!HasSearchText)
        {
            ApplyManualOrder(filtered);
        }

        _filteredItems = filtered;
    }

    private int CompareItems(DesktopItem a, DesktopItem b)
    {
        if (_settings.FoldersFirst && a.IsFolder != b.IsFolder)
        {
            return a.IsFolder ? -1 : 1;
        }

        int result = _settings.SortMode switch
        {
            SortMode.DateModified => b.Modified.CompareTo(a.Modified),
            SortMode.Type => CompareType(a, b),
            SortMode.Size => b.Size.CompareTo(a.Size),
            _ => NaturalStringComparer.Instance.Compare(a.DisplayName, b.DisplayName)
        };

        if (result == 0)
        {
            result = NaturalStringComparer.Instance.Compare(a.DisplayName, b.DisplayName);
        }

        return result;
    }

    private static int CompareType(DesktopItem a, DesktopItem b)
    {
        int result = StringComparer.OrdinalIgnoreCase.Compare(a.TypeLabel, b.TypeLabel);
        return result != 0
            ? result
            : NaturalStringComparer.Instance.Compare(a.DisplayName, b.DisplayName);
    }

    private void UpdatePage(
        ISet<string>? restoreSelection = null,
        string? selectPath = null,
        bool rebuildPages = true)
    {
        EndRubberBand();

        int capacity = Math.Max(1, Columns * Rows);
        if (rebuildPages || _pages.Count == 0 || _pagesCapacity != capacity)
        {
            _pages = BuildPages(capacity);
            _pagesCapacity = capacity;
            ResetPagePaging();
        }

        if (!string.IsNullOrEmpty(selectPath))
        {
            int selectPage = _pages.FindIndex(page => page.Items.Exists(item =>
                string.Equals(item.FullPath, selectPath, StringComparison.OrdinalIgnoreCase)));

            if (selectPage >= 0)
            {
                _pageIndex = selectPage;
            }
        }

        int pageCount = Math.Max(1, _pages.Count);
        _pageCount = pageCount;
        _pageIndex = Math.Clamp(_pageIndex, 0, pageCount - 1);

        PageSlice slice = _pages.Count > 0 ? _pages[_pageIndex] : new PageSlice();
        List<DesktopItem> pageItems = slice.Items;

        CurrentGroupText = string.IsNullOrEmpty(slice.Group)
            ? string.Empty
            : I18n.F("Pager.GroupLabel", LocalizeGroup(slice.Group), slice.GroupTotal);
        ShowGroupBadge = !string.IsNullOrEmpty(slice.Group);

        _updatingPage = true;
        try
        {
            if (PageList.SelectedItems.Count > 0)
            {
                PageList.UnselectAll();
            }

            // Reuse the existing item slots instead of clearing the collection.
            // Clearing removes every container and the next page has to build a
            // fresh icon template for each cell; replacing an index keeps the
            // container and only rebinds its data context.
            ReplaceVisibleItems(pageItems);

            if (restoreSelection is not null && restoreSelection.Count > 0)
            {
                foreach (DesktopItem item in pageItems)
                {
                    if (restoreSelection.Contains(item.FullPath))
                    {
                        PageList.SelectedItems.Add(item);
                    }
                }
            }

            if (!string.IsNullOrEmpty(selectPath))
            {
                DesktopItem? selected = pageItems.FirstOrDefault(
                    item => string.Equals(item.FullPath, selectPath, StringComparison.OrdinalIgnoreCase));

                if (selected is not null)
                {
                    PageList.SelectedItems.Clear();
                    PageList.SelectedItems.Add(selected);
                }
            }
        }
        finally
        {
            _updatingPage = false;
        }

        if (!_pagerUpdateSuspended)
        {
            ApplyPagerPageState(slice, pageCount);
        }

        RefreshSelectionPills();

        UpdateEmptyState(pageItems.Count);
        UpdateSummary();

        // Pages switch instantly. The old fade and slide animation could leave
        // item labels blank for a moment, so the grid is always reset to a fully
        // visible, untranslated state.
        PageList.BeginAnimation(OpacityProperty, null);
        PageList.Opacity = 1;

        if (PageList.RenderTransform is TranslateTransform transform)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        _ = LoadVisibleIconsAsync(pageItems);

        // Selection restored by a refresh or a page change happens while
        // _updatingPage is set, so the change handler skips the expansion pass.
        if (_hasLoadedOnce)
        {
            PageList.UpdateLayout();
            UpdateExpandedLabel();
        }
    }

    /// <summary>
    /// Applies the page label, dot row and arrow state. Page transitions suspend
    /// this until the slide is ready, so the pager does not finish before the
    /// icons start moving.
    /// </summary>
    private void ApplyPagerPageState(PageSlice slice, int pageCount)
    {
        ShowPageDots = pageCount > 1;

        if (ShowPageDots)
        {
            if (PageDots.Count != pageCount)
            {
                PageDots.Clear();

                for (int i = 0; i < pageCount; i++)
                {
                    PageDots.Add(new PageDot
                    {
                        Index = i,
                        Label = (i + 1).ToString()
                    });
                }
            }

            for (int i = 0; i < pageCount; i++)
            {
                PageSlice dot = _pages[i];
                PageDots[i].IsCurrent = i == _pageIndex;
                PageDots[i].Tooltip = string.IsNullOrEmpty(dot.Group)
                    ? I18n.F("Pager.PageTooltip", i + 1, dot.Items.Count)
                    : I18n.F("Pager.GroupTooltip", LocalizeGroup(dot.Group), dot.GroupPage, dot.GroupPages);
            }
        }
        else
        {
            PageDots.Clear();
        }

        SchedulePagerUpdate();

        CurrentPageLabel = BuildPageLabel(slice, pageCount);
        PrevButton.IsEnabled = _pageIndex > 0;
        NextButton.IsEnabled = _pageIndex < pageCount - 1;
    }

    private async Task LoadVisibleIconsAsync(List<DesktopItem> items)
    {
        var tasks = items.Select(async item =>
        {
            if (item.Icon is not null)
            {
                return;
            }

            ImageSource? icon = await _iconService.GetAsync(item);
            if (icon is not null && item.Icon is null)
            {
                item.Icon = icon;
            }
        });

        await Task.WhenAll(tasks);
    }

    private void StartPrefetch()
    {
        _prefetchCts?.Cancel();
        _prefetchCts = new CancellationTokenSource();
        CancellationToken token = _prefetchCts.Token;
        List<DesktopItem> snapshot = _allItems.ToList();

        _ = Task.Run(async () =>
        {
            try
            {
                await _iconService.PrefetchAsync(snapshot, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A newer refresh superseded this prefetch.
            }
            catch (Exception ex)
            {
                AppLog.Write(ex, "Icon prefetch failed");
            }
        }, token);
    }

    /// <summary>
    /// Makes <see cref="VisibleItems"/> match the given page without rebuilding
    /// the list. WPF keeps one container per index, so replacing an item only
    /// rebinds that container's data; clearing and refilling the collection
    /// discards every icon template and builds it again for the next page.
    /// </summary>
    private void ReplaceVisibleItems(List<DesktopItem> items)
    {
        int shared = Math.Min(VisibleItems.Count, items.Count);

        for (int i = 0; i < shared; i++)
        {
            if (!ReferenceEquals(VisibleItems[i], items[i]))
            {
                VisibleItems[i] = items[i];
            }
        }

        for (int i = shared; i < items.Count; i++)
        {
            VisibleItems.Add(items[i]);
        }

        while (VisibleItems.Count > items.Count)
        {
            VisibleItems.RemoveAt(VisibleItems.Count - 1);
        }
    }

    private void UpdateEmptyState(int visibleCount)
    {
        if (!_hasLoadedOnce)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        if (visibleCount > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyState.Visibility = Visibility.Visible;

        if (HasSearchText)
        {
            EmptyTitle.Text = I18n.T("Empty.NoMatchesTitle");
            EmptySubtitle.Text = I18n.F("Empty.NoMatchesText", _searchText.Trim());
            return;
        }

        if (_allItems.Count == 0)
        {
            EmptyTitle.Text = I18n.T("Empty.ClearTitle");
            EmptySubtitle.Text = I18n.T("Empty.ClearText");
            return;
        }

        EmptyTitle.Text = I18n.T("Empty.PageTitle");
        EmptySubtitle.Text = I18n.T("Empty.PageText");
    }

    private void UpdateSummary()
    {
        if (!_hasLoadedOnce)
        {
            ItemSummary = I18n.T("Summary.Reading");
            return;
        }

        int selected = _updatingPage ? 0 : PageList.SelectedItems.Count;
        string pages = _pageCount == 1
            ? I18n.T("Summary.PagesOne")
            : I18n.F("Summary.Pages", _pageCount);

        if (selected > 0)
        {
            ItemSummary = selected == 1
                ? I18n.T("Summary.SelectedOne")
                : I18n.F("Summary.Selected", selected);
            return;
        }

        if (HasSearchText)
        {
            string results = _filteredItems.Count == 1
                ? I18n.T("Summary.ResultsOne")
                : I18n.F("Summary.Results", _filteredItems.Count);
            ItemSummary = I18n.F("Summary.Separator", results, pages);
            return;
        }

        string items = _allItems.Count == 1
            ? I18n.T("Summary.ItemsOne")
            : I18n.F("Summary.Items", _allItems.Count);
        ItemSummary = I18n.F("Summary.Separator", items, pages);
        Title = I18n.F("App.WindowTitle", _allItems.Count);
    }

    private void ResetPagePaging()
    {
        CancelPageSwipe();

        // The page set changed, so queued steps from the old set are meaningless.
        _wheelStepGate.Reset();
        _swipeGesture.Reset();
        _wheelStepTimer.Stop();
    }

    private void GoToPage(int targetPage, bool lightweight = false)
    {
        CancelPageSwipe();

        int target = Math.Clamp(targetPage, 0, Math.Max(0, _pageCount - 1));
        if (target == _pageIndex)
        {
            return;
        }

        int direction = target > _pageIndex ? 1 : -1;

        // Snapshot the outgoing page, then the incoming one, and slide the two
        // bitmaps across each other. The live list stays at rest underneath, so
        // no item container is rendered or measured during the animation.
        BitmapSource? outgoing = CapturePageBitmap();

        _pagerUpdateSuspended = true;
        _pageIndex = target;
        UpdatePage(rebuildPages: false);
        _pagerUpdateSuspended = false;

        BitmapSource? incoming = null;

        if (outgoing is not null)
        {
            PageList.UpdateLayout();
            incoming = CapturePageBitmap();
        }

        // Start the pager label/dots and the icon slide in the same frame.
        ApplyPagerPageState(_pages[_pageIndex], _pageCount);

        if (outgoing is not null && incoming is not null)
        {
            AnimatePageSlide(outgoing, incoming, direction);
        }
        else
        {
            AnimatePageEnter(direction, lightweight);
        }
    }

    /// <summary>
    /// Slides two page snapshots past each other: the outgoing page moves out
    /// and the incoming page moves in. The live list is already at rest
    /// underneath, so the animation only moves bitmaps and never renders item
    /// containers. The slide is shorter than one page-step interval so every
    /// step finishes before the next one.
    /// </summary>
    private void AnimatePageSlide(
        BitmapSource outgoing,
        BitmapSource incoming,
        int direction)
    {
        double width = PageList.ActualWidth;
        double height = PageList.ActualHeight;
        if (width < 80 || height < 80)
        {
            AnimatePageEnter(direction, lightweight: true);
            return;
        }

        PageList.BeginAnimation(OpacityProperty, null);
        // The page bitmaps have transparent gaps (the wallpaper shows through),
        // so the live list must not stay visible underneath or its own icons
        // show through the moving layers as a ghost image.
        PageList.Opacity = 0;
        PageList.IsHitTestVisible = false;
        PageList.CacheMode = null;

        PageSnapshotImage.Source = outgoing;
        PageSnapshotImage.Width = width;
        PageSnapshotImage.Height = height;
        PageSnapshotImage.Visibility = Visibility.Visible;

        PageSnapshotIncomingImage.Source = incoming;
        PageSnapshotIncomingImage.Width = width;
        PageSnapshotIncomingImage.Height = height;
        PageSnapshotIncomingImage.Visibility = Visibility.Visible;

        TranslateTransform outgoingTransform = EnsureImageTransform(PageSnapshotImage);
        TranslateTransform incomingTransform = EnsureImageTransform(PageSnapshotIncomingImage);
        outgoingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        outgoingTransform.X = 0;
        incomingTransform.X = direction * width;

        StartSlideFrameProbe();
        int token = ++_pageAnimationToken;

        // A single page change gets a longer, smoother slide. A burst of input
        // (wheel or swipe) keeps the short slide so steps do not stack up.
        long now = Environment.TickCount64;
        bool rapid = now - _lastPageChangeAt < 300;
        _lastPageChangeAt = now;

        TimeSpan duration = TimeSpan.FromMilliseconds(rapid ? 200 : 240);
        var ease = CreatePageSpring(duration.TotalSeconds);

        var outgoingSlide = new DoubleAnimation(0, -direction * width, duration)
        {
            EasingFunction = ease
        };
        var incomingSlide = new DoubleAnimation(direction * width, 0, duration)
        {
            EasingFunction = ease
        };

        incomingSlide.Completed += (_, _) =>
        {
            if (token != _pageAnimationToken)
            {
                return;
            }

            StopSlideFrameProbe(duration);
            PageSnapshotImage.Visibility = Visibility.Collapsed;
            PageSnapshotImage.Source = null;
            PageSnapshotIncomingImage.Visibility = Visibility.Collapsed;
            PageSnapshotIncomingImage.Source = null;
            outgoingTransform.X = 0;
            incomingTransform.X = 0;
            PageList.Opacity = 1;
            PageList.IsHitTestVisible = true;
        };

        outgoingTransform.BeginAnimation(
            TranslateTransform.XProperty,
            outgoingSlide,
            HandoffBehavior.SnapshotAndReplace);
        incomingTransform.BeginAnimation(
            TranslateTransform.XProperty,
            incomingSlide,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void StartSlideFrameProbe()
    {
        StopSlideFrameProbe(TimeSpan.Zero, log: false);
        _slideCpuStart = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
        _slideFrames = 0;
        _slideLastTick = 0;
        _slideWorstTick = 0;

        _slideFrameHandler = (_, _) =>
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();

            if (_slideLastTick != 0)
            {
                _slideWorstTick = Math.Max(_slideWorstTick, now - _slideLastTick);
            }

            _slideLastTick = now;
            _slideFrames++;
        };

        CompositionTarget.Rendering += _slideFrameHandler;
    }

    private void StopSlideFrameProbe(TimeSpan duration, bool log = true)
    {
        if (_slideFrameHandler is null)
        {
            return;
        }

        CompositionTarget.Rendering -= _slideFrameHandler;
        _slideFrameHandler = null;

        if (!log)
        {
            return;
        }

        double worstMs = _slideWorstTick * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        TimeSpan cpu = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - _slideCpuStart;
        double cpuPercent = duration.TotalMilliseconds > 0
            ? cpu.TotalMilliseconds / duration.TotalMilliseconds * 100
            : 0;

        AppLog.Write(
            $"Slide {duration.TotalMilliseconds:0} ms: {_slideFrames} frames, worst gap {worstMs:0.0} ms, cpu {cpuPercent:0}%");
    }

    private static TranslateTransform EnsureImageTransform(Image image)
    {
        if (image.RenderTransform is TranslateTransform transform)
        {
            return transform;
        }

        transform = new TranslateTransform();
        image.RenderTransform = transform;
        return transform;
    }

    /// <summary>
    /// Fluent-style page entry: the new page fades in with a short directional
    /// offset. No full-page snapshot or full-width slide is rendered, which keeps
    /// fast paging cheap.
    /// </summary>
    private void AnimatePageEnter(int direction, bool lightweight)
    {
        PageList.CacheMode = null;
        PageSnapshotImage.BeginAnimation(TranslateTransform.XProperty, null);
        PageSnapshotImage.Visibility = Visibility.Collapsed;
        PageSnapshotImage.Source = null;
        PageSnapshotIncomingImage.BeginAnimation(TranslateTransform.XProperty, null);
        PageSnapshotIncomingImage.Visibility = Visibility.Collapsed;
        PageSnapshotIncomingImage.Source = null;

        TranslateTransform transform = EnsurePageTransform();
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        double offset = direction * (lightweight ? 7 : 11);
        transform.X = offset;

        PageList.BeginAnimation(OpacityProperty, null);
        double startOpacity = lightweight ? 0.7 : 0.55;
        PageList.Opacity = startOpacity;
        PageList.IsHitTestVisible = true;

        int token = ++_pageAnimationToken;

        double fadeMs = lightweight ? 90 : 120;
        double slideMs = lightweight ? 180 : 240;

        var fade = new DoubleAnimation(startOpacity, 1, TimeSpan.FromMilliseconds(fadeMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(offset, 0, TimeSpan.FromMilliseconds(slideMs))
        {
            EasingFunction = CreatePageSpring(slideMs / 1000.0)
        };

        slide.Completed += (_, _) =>
        {
            if (token != _pageAnimationToken)
            {
                return;
            }

            PageList.BeginAnimation(OpacityProperty, null);
            PageList.Opacity = 1;
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        };

        PageList.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        transform.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    private BitmapSource? CapturePageBitmap()
    {
        if (_cleanedUp || PageList.ActualWidth < 40 || PageList.ActualHeight < 40)
        {
            return null;
        }

        try
        {
            // The snapshot must show a settled page. A slide may still be
            // running when the next step arrives, so snap the list back to its
            // resting position before rendering it.
            TranslateTransform transform = EnsurePageTransform();
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
            PageSnapshotImage.Visibility = Visibility.Collapsed;

            // Render at 1x DIP. The window is hardware composited now, so the
            // GPU scales the snapshot for free during the slide; a device-sized
            // buffer would only make every capture four times as expensive.
            int pixelWidth = Math.Max(1, (int)Math.Round(PageList.ActualWidth));
            int pixelHeight = Math.Max(1, (int)Math.Round(PageList.ActualHeight));

            var bitmap = new RenderTargetBitmap(
                pixelWidth,
                pixelHeight,
                96,
                96,
                PixelFormats.Pbgra32);
            bitmap.Render(PageList);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            AppLog.Write(ex, "Could not capture the page snapshot");
            return null;
        }
    }

    private TranslateTransform EnsurePageTransform()
    {
        if (PageList.RenderTransform is TranslateTransform transform)
        {
            return transform;
        }

        transform = new TranslateTransform();
        PageList.RenderTransform = transform;
        return transform;
    }

    private void RecalculateGrid(bool force = false)
    {
        double availableWidth = PageArea.ActualWidth;
        double availableHeight = PageArea.ActualHeight;
        if (availableWidth < 80 || availableHeight < 80)
        {
            return;
        }

        int columnSpacing = Math.Clamp(_settings.ColumnSpacing, 0, 48);
        int rowSpacing = Math.Clamp(_settings.RowSpacing, 0, 48);

        int columns = _settings.GridColumns > 0
            ? Math.Clamp(_settings.GridColumns, 2, 24)
            : Math.Max(2, (int)Math.Floor((availableWidth - 8) / (_tileWidth + columnSpacing)));

        int rows = _settings.GridRows > 0
            ? Math.Clamp(_settings.GridRows, 1, 16)
            : Math.Max(1, (int)Math.Floor((availableHeight - 8) / (_tileHeight + rowSpacing)));

        // Icons never grow past the cell they live in, so a denser grid shrinks them.
        double cellWidth = availableWidth / columns;
        double cellHeight = availableHeight / rows;
        double maxIcon = Math.Min(
            Math.Max(0, cellWidth - columnSpacing) * 0.55,
            Math.Max(0, cellHeight - rowSpacing) * 0.55);
        double iconSize = Math.Clamp(Math.Min(_requestedIconSize, maxIcon), 20, _requestedIconSize);

        IconSize = iconSize;
        double fontScale = FontScaleFactor;
        TileFontSize = Math.Clamp(iconSize * 0.18, 10, 16) * fontScale;
        TileNameHeight = Math.Clamp(iconSize * 0.5, 24, 60) * fontScale;
        TileMargin = new Thickness(
            2 + columnSpacing / 2.0,
            2 + rowSpacing / 2.0,
            2 + columnSpacing / 2.0,
            2 + rowSpacing / 2.0);

        if (!force && columns == _columns && rows == _rows)
        {
            return;
        }

        Columns = columns;
        Rows = rows;
        AppLog.Write($"Layout {ActualWidth:0}x{ActualHeight:0} dip, page {availableWidth:0}x{availableHeight:0}, grid {columns}x{rows}, tile {_tileWidth}x{_tileHeight}, icon {iconSize:0}, render tier {RenderCapability.Tier >> 16}, dpi {VisualTreeHelper.GetDpi(this).PixelsPerDip:0.##}");

        if (_hasLoadedOnce)
        {
            UpdatePage();
        }
    }

    private void ApplyDensity(TileDensity density)
    {
        _settings.Density = density;

        switch (density)
        {
            case TileDensity.Compact:
                _requestedIconSize = 44;
                _tileWidth = 108;
                _tileHeight = 116;
                break;
            case TileDensity.Large:
                _requestedIconSize = 96;
                _tileWidth = 210;
                _tileHeight = 216;
                break;
            default:
                _requestedIconSize = 72;
                _tileWidth = 168;
                _tileHeight = 168;
                break;
        }

        if (_settings.IconSize > 0)
        {
            _requestedIconSize = Math.Clamp(_settings.IconSize, 24, 160);
            _tileWidth = _requestedIconSize * 2.33;
            _tileHeight = _requestedIconSize * 2.33;
        }

        IconSize = _requestedIconSize;
        double fontScale = FontScaleFactor;
        TileFontSize = Math.Clamp(_requestedIconSize * 0.18, 10, 16) * fontScale;
        TileNameHeight = Math.Clamp(_requestedIconSize * 0.5, 24, 60) * fontScale;
    }

    private void SaveSettings()
    {
        _settingsService.Save(_settings);
    }

    private void UpdateSortLabel()
    {
        SortLabelText.Text = _settings.SortMode switch
        {
            SortMode.DateModified => I18n.T("Sort.Date"),
            SortMode.Type => I18n.T("Sort.Type"),
            SortMode.Size => I18n.T("Sort.Size"),
            _ => I18n.T("Sort.Name")
        };

        ManualOrderGlyph.Visibility = _settings.ManualOrder.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateTrayText()
    {
        if (_trayIcon is null || _cleanedUp)
        {
            return;
        }

        _trayIcon.Text = I18n.F("App.TrayTooltip", _allItems.Count, _pageCount);
    }

    private void ShowToast(string message)
    {
        if (_cleanedUp)
        {
            return;
        }

        ToastText.Text = message;
        ToastHost.Visibility = Visibility.Visible;
        ToastHost.BeginAnimation(OpacityProperty, null);
        ToastHost.Opacity = 0;

        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ToastTranslate.Y = -10;

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140));
        var slide = new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        ToastHost.BeginAnimation(OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);

        _toastTimer.Stop();

        if (!_layoutEditing)
        {
            _toastTimer.Start();
        }
    }

    private void ToastTimer_Tick(object? sender, EventArgs e)
    {
        if (_layoutEditing)
        {
            return;
        }

        _toastTimer.Stop();
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
        fadeOut.Completed += (_, _) => ToastHost.Visibility = Visibility.Collapsed;
        ToastHost.BeginAnimation(OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
    }

    private void Window_PreviewMouseActivity(object sender, MouseButtonEventArgs e)
    {
        ShowChrome();
    }

    private void ChromeTimer_Tick(object? sender, EventArgs e)
    {
        if (_cleanedUp)
        {
            return;
        }

        if (DateTime.UtcNow - _lastWatchdogCheck >= TimeSpan.FromSeconds(30))
        {
            _lastWatchdogCheck = DateTime.UtcNow;
            IconWatchdog.EnsureRunning();
        }

        Point cursor = Mouse.GetPosition(this);
        if (cursor != _lastCursorPosition)
        {
            _lastCursorPosition = cursor;
            ShowChrome();
            return;
        }

        if (_settings.AlwaysShowChrome)
        {
            ShowChrome();
            return;
        }

        if (!_chromeVisible)
        {
            return;
        }

        if (_settingsOpen ||
            _layoutEditing ||
            SearchBox.IsKeyboardFocusWithin ||
            _renamingItem is not null ||
            HeaderBar.IsMouseOver ||
            PagerBar.IsMouseOver ||
            SummaryText.IsMouseOver ||
            HintText.IsMouseOver ||
            GroupBadge.IsMouseOver)
        {
            _lastChromeActivity = DateTime.UtcNow;
            return;
        }

        if (DateTime.UtcNow - _lastChromeActivity >= ChromeIdleDelay)
        {
            HideChrome();
        }
    }

    private void ShowChrome()
    {
        if (_cleanedUp)
        {
            return;
        }

        _lastChromeActivity = DateTime.UtcNow;

        if (_chromeVisible)
        {
            return;
        }

        _chromeVisible = true;
        HeaderBar.IsHitTestVisible = true;
        AnimateChrome(1);
    }

    private void HideChrome()
    {
        if (_cleanedUp || !_chromeVisible)
        {
            return;
        }

        _chromeVisible = false;
        HeaderBar.IsHitTestVisible = false;
        AnimateChrome(0);
    }

    private void AnimateChrome(double targetOpacity)
    {
        double headerTarget = targetOpacity;
        double footerTarget = targetOpacity > 0 ? 1 : 0.7;

        var headerFade = new DoubleAnimation(headerTarget, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var footerFade = new DoubleAnimation(footerTarget, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        headerFade.Completed += (_, _) =>
        {
            HeaderBar.BeginAnimation(OpacityProperty, null);
            HeaderBar.Opacity = headerTarget;
        };
        footerFade.Completed += (_, _) =>
        {
            foreach (FrameworkElement element in new FrameworkElement[] { PagerBar, SummaryText, HintText })
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = footerTarget;
            }
        };

        HeaderBar.BeginAnimation(OpacityProperty, headerFade, HandoffBehavior.SnapshotAndReplace);
        foreach (FrameworkElement element in new FrameworkElement[] { PagerBar, SummaryText, HintText })
        {
            element.BeginAnimation(OpacityProperty, footerFade, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void InitializeChromeLayout()
    {
        _chromeElements[HeaderBar] = "header";
        _chromeElements[PagerBar] = "pager";
        _chromeElements[SummaryText] = "summary";
        _chromeElements[HintText] = "hint";
        _chromeElements[GroupBadge] = "groups";
        _chromeElements[ToastHost] = "toast";

        foreach (FrameworkElement element in _chromeElements.Keys)
        {
            _chromeDefaultSizes[element] = (element.Width, element.Height);

            element.PreviewMouseLeftButtonDown += Chrome_PreviewMouseDown;
            element.PreviewMouseMove += Chrome_PreviewMouseMove;
            element.PreviewMouseLeftButtonUp += Chrome_PreviewMouseUp;
            element.SizeChanged += (_, _) =>
            {
                UpdateLayoutEditorOverlays();

                if (_resizeElement is not null || _dragElement is not null)
                {
                    return;
                }

                if (_chromeElements.TryGetValue(element, out string? key) &&
                    _settings.Layout.TryGetValue(key, out ChromePosition? saved) &&
                    saved.X.HasValue &&
                    saved.Y.HasValue)
                {
                    return;
                }

                // Content-driven elements (the pager especially) start small and
                // grow once the pages are built; keep default layouts centered.
                ApplyChromeLayout();
            };
        }

        PagerBar.SizeChanged += (_, _) =>
        {
            UpdatePagerFade();

            if (_resizeElement is null && _dragElement is null)
            {
                SchedulePagerUpdate();
            }
        };

        RootGrid.SizeChanged += (_, _) => ApplyChromeLayout();
    }

    private void ApplyChromeLayout()
    {
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;
        if (width < 10 || height < 10)
        {
            return;
        }

        foreach ((FrameworkElement element, string key) in _chromeElements)
        {
            _settings.Layout.TryGetValue(key, out ChromePosition? saved);
            MigrateChromeScale(element, saved);
            ApplyChromeSize(element, key, saved);

            double elementWidth = saved?.Width ??
                (element.ActualWidth > 0 ? element.ActualWidth : element.DesiredSize.Width);
            double elementHeight = saved?.Height ??
                (element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height);

            double x;
            double y;

            if (saved is not null && saved.X.HasValue && saved.Y.HasValue)
            {
                x = saved.X.Value * width;
                y = saved.Y.Value * height;
            }
            else
            {
                (x, y) = key switch
                {
                    "pager" => ((width - elementWidth) / 2, height - elementHeight - 10),
                    "summary" => (16, height - elementHeight - 12),
                    "hint" => (width - elementWidth - 16, height - elementHeight - 12),
                    "groups" => (16, 62),
                    "toast" => ((width - elementWidth) / 2, 64),
                    _ => (0d, 0d)
                };
            }

            x = Math.Clamp(x, 0, Math.Max(0, width - elementWidth));
            y = Math.Clamp(y, 0, Math.Max(0, height - elementHeight));
            element.Margin = new Thickness(x, y, 0, 0);
        }

        if (_layoutNeedsSave)
        {
            _layoutNeedsSave = false;
            SaveSettings();
        }

        UpdateLayoutEditorOverlays();
    }

    /// <summary>
    /// Older builds stored visual scale factors. Turn them into a real layout
    /// size once, so the content reflows instead of staying stretched.
    /// </summary>
    private void MigrateChromeScale(FrameworkElement element, ChromePosition? saved)
    {
        if (saved is null ||
            saved.Width.HasValue ||
            saved.Height.HasValue ||
            (!saved.Scale.HasValue && !saved.ScaleX.HasValue && !saved.ScaleY.HasValue))
        {
            return;
        }

        if (element.ActualWidth < 2 || element.ActualHeight < 2)
        {
            return;
        }

        double scaleX = saved.ScaleX ?? saved.Scale ?? 1;
        double scaleY = saved.ScaleY ?? saved.Scale ?? 1;

        if (Math.Abs(scaleX - 1) > 0.001)
        {
            saved.Width = element.ActualWidth * scaleX;
        }

        if (Math.Abs(scaleY - 1) > 0.001)
        {
            saved.Height = element.ActualHeight * scaleY;
        }

        saved.Scale = null;
        saved.ScaleX = null;
        saved.ScaleY = null;
        _layoutNeedsSave = true;
    }

    private void ApplyChromeSize(FrameworkElement element, string key, ChromePosition? saved)
    {
        (double defaultWidth, double defaultHeight) = _chromeDefaultSizes.TryGetValue(element, out var defaults)
            ? defaults
            : (double.NaN, double.NaN);

        if (key == "header")
        {
            HeaderBar.HorizontalAlignment = saved?.Width.HasValue == true
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Stretch;
        }

        if (key == "pager")
        {
            // The configured width is the resting size. While the page dots
            // overflow, the bar gets a short tail for the fade-out.
            double baseWidth = saved?.Width ?? defaultWidth;
            element.Height = saved?.Height ?? defaultHeight;
            element.Width = _pagerOverflow && !double.IsNaN(baseWidth)
                ? baseWidth + PagerFadeTail
                : baseWidth;
            return;
        }

        element.Width = saved?.Width ?? defaultWidth;
        element.Height = saved?.Height ?? defaultHeight;
    }

    private void Chrome_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_layoutEditing || sender is not FrameworkElement element)
        {
            return;
        }

        if (TryGetResizeAxis(element, e.GetPosition(element), out ResizeAxis axis))
        {
            _resizeElement = element;
            _resizeAxis = axis;
            _resizeBaselineSet = false;
            _resizeStartMouse = e.GetPosition(RootGrid);
            _resizeStartWidth = element.Width is double width && !double.IsNaN(width)
                ? width
                : element.ActualWidth;
            _resizeStartHeight = element.Height is double height && !double.IsNaN(height)
                ? height
                : element.ActualHeight;


            element.CaptureMouse();
            e.Handled = true;
            return;
        }

        _dragElement = element;
        _dragStartPoint = e.GetPosition(RootGrid);
        _dragStartMargin = element.Margin;
        element.CaptureMouse();
        e.Handled = true;
    }

    private static bool TryGetResizeAxis(FrameworkElement element, Point local, out ResizeAxis axis)
    {
        const double grip = 16;

        bool right = local.X >= element.ActualWidth - grip;
        bool bottom = local.Y >= element.ActualHeight - grip;
        bool left = local.X <= grip;
        bool top = local.Y <= grip;

        if (right && bottom)
        {
            axis = ResizeAxis.Both;
            return true;
        }

        if (right && top)
        {
            axis = ResizeAxis.Horizontal;
            return true;
        }

        if (left && bottom)
        {
            axis = ResizeAxis.Vertical;
            return true;
        }

        axis = ResizeAxis.Both;
        return false;
    }

    private void Chrome_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_layoutEditing)
        {
            return;
        }

        if (_resizeElement is null &&
            _dragElement is null &&
            sender is FrameworkElement hover &&
            e.LeftButton != MouseButtonState.Pressed)
        {
            hover.Cursor = TryGetResizeAxis(hover, e.GetPosition(hover), out ResizeAxis hoverAxis)
                ? hoverAxis switch
                {
                    ResizeAxis.Horizontal => Cursors.SizeWE,
                    ResizeAxis.Vertical => Cursors.SizeNS,
                    _ => Cursors.SizeNWSE
                }
                : Cursors.SizeAll;
        }

        if (_resizeElement is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            FrameworkElement element = _resizeElement;
            Point pointer = e.GetPosition(RootGrid);

            // The first move sample may be the touch position jumping in from
            // (0,0). Use it as the baseline and start resizing from there.
            if (!_resizeBaselineSet)
            {
                _resizeBaselineSet = true;
                _resizeStartMouse = pointer;
                e.Handled = true;
                return;
            }

            double deltaX = pointer.X - _resizeStartMouse.X;
            double deltaY = pointer.Y - _resizeStartMouse.Y;
            double maxWidth = Math.Max(40, RootGrid.ActualWidth - element.Margin.Left);
            double maxHeight = Math.Max(20, RootGrid.ActualHeight - element.Margin.Top);

            const double deadZone = 4;

            bool resizeWidth = _resizeAxis is ResizeAxis.Horizontal or ResizeAxis.Both &&
                               Math.Abs(deltaX) >= deadZone;
            bool resizeHeight = _resizeAxis is ResizeAxis.Vertical or ResizeAxis.Both &&
                                Math.Abs(deltaY) >= deadZone;

            double newWidth = resizeWidth
                ? Math.Clamp(_resizeStartWidth + deltaX, 40, maxWidth)
                : element.Width is double currentWidth && !double.IsNaN(currentWidth)
                    ? currentWidth
                    : element.ActualWidth;
            double newHeight = resizeHeight
                ? Math.Clamp(_resizeStartHeight + deltaY, 20, maxHeight)
                : element.Height is double currentHeight && !double.IsNaN(currentHeight)
                    ? currentHeight
                    : element.ActualHeight;

            bool resizeSnapping = (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
            double? resizeGuideX = null;
            double? resizeGuideY = null;

            if (resizeSnapping && resizeWidth)
            {
                double right = SnapEdge(
                    element.Margin.Left + newWidth,
                    BuildSnapTargets(element, horizontal: true),
                    out resizeGuideX);

                newWidth = Math.Clamp(right - element.Margin.Left, 40, maxWidth);
            }

            if (resizeSnapping && resizeHeight)
            {
                double bottom = SnapEdge(
                    element.Margin.Top + newHeight,
                    BuildSnapTargets(element, horizontal: false),
                    out resizeGuideY);

                newHeight = Math.Clamp(bottom - element.Margin.Top, 20, maxHeight);
            }

            if (resizeWidth)
            {
                if (element == HeaderBar)
                {
                    HeaderBar.HorizontalAlignment = HorizontalAlignment.Left;
                }

                element.Width = newWidth;
            }

            if (resizeHeight)
            {
                element.Height = newHeight;
            }

            element.UpdateLayout();
            ClampChromePosition(element);
            UpdateSnapGuides(resizeGuideX, resizeGuideY);
            UpdateLayoutEditorOverlays();
            e.Handled = true;
            return;
        }

        if (_dragElement is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point point = e.GetPosition(RootGrid);
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;
        double elementWidth = _dragElement.ActualWidth;
        double elementHeight = _dragElement.ActualHeight;

        double x = _dragStartMargin.Left + (point.X - _dragStartPoint.X);
        double y = _dragStartMargin.Top + (point.Y - _dragStartPoint.Y);

        if (_dragElement == HeaderBar)
        {
            // The header spans the whole width, so only vertical movement matters.
            x = 0;
        }

        bool snapping = (Keyboard.Modifiers & ModifierKeys.Alt) == 0;
        double? guideX = null;
        double? guideY = null;

        if (snapping)
        {
            if (_dragElement != HeaderBar)
            {
                x = SnapPosition(x, elementWidth, BuildSnapTargets(_dragElement, horizontal: true), out guideX);
            }

            y = SnapPosition(y, elementHeight, BuildSnapTargets(_dragElement, horizontal: false), out guideY);
        }

        x = Math.Clamp(x, 0, Math.Max(0, width - elementWidth));
        y = Math.Clamp(y, 0, Math.Max(0, height - elementHeight));
        _dragElement.Margin = new Thickness(x, y, 0, 0);
        UpdateSnapGuides(guideX, guideY);
        UpdateLayoutEditorOverlays();
        e.Handled = true;
    }

    private void Chrome_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizeElement is not null)
        {
            FrameworkElement resized = _resizeElement;
            _resizeElement = null;
            resized.ReleaseMouseCapture();


            if (_layoutEditing)
            {
                SaveChromePosition(resized);
                ApplyChromeLayout();
            }

            UpdateSnapGuides(null, null);
            e.Handled = true;
            return;
        }

        if (_dragElement is null)
        {
            return;
        }

        FrameworkElement element = _dragElement;
        _dragElement = null;
        element.ReleaseMouseCapture();

        if (!_layoutEditing)
        {
            return;
        }

        SaveChromePosition(element);
        UpdateSnapGuides(null, null);
        e.Handled = true;
    }

    private void SaveChromePosition(FrameworkElement element)
    {
        if (!_chromeElements.TryGetValue(element, out string? key))
        {
            return;
        }

        double width = Math.Max(1, RootGrid.ActualWidth);
        double height = Math.Max(1, RootGrid.ActualHeight);

        if (!_settings.Layout.TryGetValue(key, out ChromePosition? position))
        {
            position = new ChromePosition();
            _settings.Layout[key] = position;
        }

        position.X = element.Margin.Left / width;
        position.Y = element.Margin.Top / height;
        double? savedWidth = element.Width is double elementWidth && !double.IsNaN(elementWidth)
            ? elementWidth
            : null;

        // The fade tail is a transient part of the pager, not its resting size.
        if (key == "pager" && _pagerOverflow && savedWidth.HasValue)
        {
            savedWidth = Math.Max(1, savedWidth.Value - PagerFadeTail);
        }

        position.Width = savedWidth;
        position.Height = element.Height is double elementHeight && !double.IsNaN(elementHeight)
            ? elementHeight
            : null;
        position.Scale = null;
        position.ScaleX = null;
        position.ScaleY = null;
        SaveSettings();
    }

    private void SetLayoutEditing(bool enabled)
    {
        if (_layoutEditing == enabled)
        {
            return;
        }

        _layoutEditing = enabled;

        if (enabled)
        {
            BuildLayoutEditor();
            ShowLayoutToolbar();

            ToastHost.IsHitTestVisible = true;
            ShowToast(I18n.T("Toast.LayoutPreview"));
            _toastTimer.Stop();
            UpdateLayoutEditorOverlays();

            foreach (FrameworkElement element in _chromeElements.Keys)
            {
                element.Cursor = Cursors.SizeAll;
            }
        }
        else
        {
            if (_dragElement is not null)
            {
                _dragElement.ReleaseMouseCapture();
                _dragElement = null;
            }

            _resizeElement = null;
            LayoutEditorCanvas.Visibility = Visibility.Collapsed;
            LayoutEditorCanvas.Children.Clear();
            _layoutOutlines.Clear();
            _layoutGrips.Clear();
            _layoutGuideVertical = null;
            _layoutGuideHorizontal = null;
            HideLayoutToolbar();

            ToastHost.IsHitTestVisible = false;
            _toastTimer.Stop();
            ToastHost.Visibility = Visibility.Collapsed;

            foreach (FrameworkElement element in _chromeElements.Keys)
            {
                element.Cursor = Cursors.Arrow;
            }
        }

        UpdateLayoutEditButton();
        ShowChrome();
    }

    private void UpdateLayoutEditButton()
    {
        if (LayoutEditButton is not null)
        {
            LayoutEditButton.Content = I18n.T(_layoutEditing ? "Layout.Done" : "Layout.Adjust");
        }
    }

    private void BuildLayoutEditor()
    {
        LayoutEditorCanvas.Children.Clear();
        _layoutOutlines.Clear();
        _layoutGrips.Clear();

        foreach (FrameworkElement element in _chromeElements.Keys)
        {
            var outline = new Shapes.Rectangle
            {
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                RadiusX = 10,
                RadiusY = 10,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            outline.SetResourceReference(Shapes.Shape.StrokeProperty, "AccentBrush");

            var grips = new List<(ResizeAxis Axis, Thumb Grip)>
            {
                (ResizeAxis.Horizontal, CreateLayoutGrip("LayoutGripEWThumb")),
                (ResizeAxis.Vertical, CreateLayoutGrip("LayoutGripNSThumb")),
                (ResizeAxis.Both, CreateLayoutGrip("LayoutGripThumb"))
            };

            _layoutOutlines[element] = outline;
            _layoutGrips[element] = grips;
            LayoutEditorCanvas.Children.Add(outline);

            foreach ((_, Thumb grip) in grips)
            {
                LayoutEditorCanvas.Children.Add(grip);
            }
        }

        LayoutEditorCanvas.Visibility = Visibility.Visible;

        // Guides are added last so they draw above the outlines.
        _layoutGuideVertical = CreateLayoutGuide();
        _layoutGuideHorizontal = CreateLayoutGuide();
        LayoutEditorCanvas.Children.Add(_layoutGuideVertical);
        LayoutEditorCanvas.Children.Add(_layoutGuideHorizontal);

        UpdateLayoutEditorOverlays();
    }

    private Thumb CreateLayoutGrip(string styleKey)
    {
        // Purely visual: the element's own mouse handlers detect the grip area,
        // so no Thumb drag machinery can feed its position back into the size.
        return new Thumb
        {
            Style = (Style)FindResource(styleKey),
            IsHitTestVisible = false
        };
    }

    private void UpdateLayoutEditorOverlays()
    {
        if (!_layoutEditing || LayoutEditorCanvas.Visibility != Visibility.Visible)
        {
            return;
        }

        foreach (FrameworkElement element in _chromeElements.Keys)
        {
            bool visible = element.IsVisible && element.ActualWidth > 1 && element.ActualHeight > 1;
            double width = element.ActualWidth;
            double height = element.ActualHeight;
            double x = element.Margin.Left;
            double y = element.Margin.Top;

            if (_layoutOutlines.TryGetValue(element, out Shapes.Rectangle? outline))
            {
                outline.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                outline.Width = Math.Max(0, width);
                outline.Height = Math.Max(0, height);
                Canvas.SetLeft(outline, x);
                Canvas.SetTop(outline, y);
            }

            if (!_layoutGrips.TryGetValue(element, out List<(ResizeAxis Axis, Thumb Grip)>? grips))
            {
                continue;
            }

            foreach ((ResizeAxis axis, Thumb grip) in grips)
            {
                grip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

                double gripWidth = grip.Width > 0 ? grip.Width : ResizeGripSize;
                double gripHeight = grip.Height > 0 ? grip.Height : ResizeGripSize;

                double gripX;
                double gripY;

                switch (axis)
                {
                    case ResizeAxis.Horizontal:
                        // Width grip: inside the top-right corner.
                        gripX = x + width - gripWidth - 1;
                        gripY = y + 1;
                        break;

                    case ResizeAxis.Vertical:
                        // Height grip: inside the bottom-left corner.
                        gripX = x + 1;
                        gripY = y + height - gripHeight - 1;
                        break;

                    default:
                        gripX = x + width - gripWidth - 1;
                        gripY = y + height - gripHeight - 1;
                        break;
                }

                gripX = Math.Clamp(gripX, 0, Math.Max(0, RootGrid.ActualWidth - gripWidth));
                gripY = Math.Clamp(gripY, 0, Math.Max(0, RootGrid.ActualHeight - gripHeight));
                Canvas.SetLeft(grip, gripX);
                Canvas.SetTop(grip, gripY);
            }
        }
    }

    private void ClampChromePosition(FrameworkElement element)
    {
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;
        double elementWidth = element.ActualWidth;
        double elementHeight = element.ActualHeight;

        double x = Math.Clamp(element.Margin.Left, 0, Math.Max(0, width - elementWidth));
        double y = Math.Clamp(element.Margin.Top, 0, Math.Max(0, height - elementHeight));
        element.Margin = new Thickness(x, y, 0, 0);
    }

    private static Shapes.Line CreateLayoutGuide()
    {
        var line = new Shapes.Line
        {
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 3 },
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            SnapsToDevicePixels = true
        };

        line.SetResourceReference(Shapes.Shape.StrokeProperty, "AccentBrush");
        return line;
    }

    /// <summary>
    /// Edges and centres a chrome element can align to: the window edges and
    /// centre, plus the edges and centre of every other chrome element.
    /// </summary>
    private List<double> BuildSnapTargets(FrameworkElement element, bool horizontal)
    {
        double extent = horizontal ? RootGrid.ActualWidth : RootGrid.ActualHeight;
        var targets = new List<double> { 0, extent / 2, extent };

        foreach (FrameworkElement other in _chromeElements.Keys)
        {
            if (ReferenceEquals(other, element) || !other.IsVisible)
            {
                continue;
            }

            double offset = horizontal ? other.Margin.Left : other.Margin.Top;
            double size = horizontal ? other.ActualWidth : other.ActualHeight;
            targets.Add(offset);
            targets.Add(offset + size / 2);
            targets.Add(offset + size);
        }

        return targets;
    }

    /// <summary>
    /// Snaps a moving element so its leading edge, trailing edge or centre lands
    /// on the nearest target inside the snap distance.
    /// </summary>
    private static double SnapPosition(
        double position,
        double size,
        IReadOnlyList<double> targets,
        out double? guide)
    {
        double best = LayoutSnapDistance;
        double result = position;
        guide = null;

        foreach (double target in targets)
        {
            double distance = Math.Abs(position - target);
            if (distance < best)
            {
                best = distance;
                result = target;
                guide = target;
            }

            distance = Math.Abs(position + size - target);
            if (distance < best)
            {
                best = distance;
                result = target - size;
                guide = target;
            }

            distance = Math.Abs(position + size / 2 - target);
            if (distance < best)
            {
                best = distance;
                result = target - size / 2;
                guide = target;
            }
        }

        return result;
    }

    private static double SnapEdge(double edge, IReadOnlyList<double> targets, out double? guide)
    {
        double best = LayoutSnapDistance;
        double result = edge;
        guide = null;

        foreach (double target in targets)
        {
            double distance = Math.Abs(edge - target);
            if (distance < best)
            {
                best = distance;
                result = target;
                guide = target;
            }
        }

        return result;
    }

    private void UpdateSnapGuides(double? vertical, double? horizontal)
    {
        if (_layoutGuideVertical is not null)
        {
            _layoutGuideVertical.Visibility = vertical.HasValue ? Visibility.Visible : Visibility.Collapsed;

            if (vertical is double x)
            {
                _layoutGuideVertical.X1 = x;
                _layoutGuideVertical.X2 = x;
                _layoutGuideVertical.Y1 = 0;
                _layoutGuideVertical.Y2 = RootGrid.ActualHeight;
            }
        }

        if (_layoutGuideHorizontal is not null)
        {
            _layoutGuideHorizontal.Visibility = horizontal.HasValue ? Visibility.Visible : Visibility.Collapsed;

            if (horizontal is double y)
            {
                _layoutGuideHorizontal.X1 = 0;
                _layoutGuideHorizontal.X2 = RootGrid.ActualWidth;
                _layoutGuideHorizontal.Y1 = y;
                _layoutGuideHorizontal.Y2 = y;
            }
        }
    }

    private void ShowLayoutToolbar()
    {
        LayoutToolbar.Visibility = Visibility.Visible;
        LayoutToolbar.BeginAnimation(OpacityProperty, null);
        LayoutToolbarTransform.BeginAnimation(TranslateTransform.XProperty, null);
        LayoutToolbar.Opacity = 0;
        LayoutToolbarTransform.X = 240;

        var slide = new DoubleAnimation(240, 0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            // Let the settings panel finish sliding out first, so the toolbar's
            // entrance is actually visible from the screen edge.
            BeginTime = TimeSpan.FromMilliseconds(180)
        };

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            BeginTime = TimeSpan.FromMilliseconds(180)
        };

        LayoutToolbarTransform.BeginAnimation(
            TranslateTransform.XProperty,
            slide,
            HandoffBehavior.SnapshotAndReplace);

        LayoutToolbar.BeginAnimation(
            OpacityProperty,
            fade,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void HideLayoutToolbar()
    {
        if (LayoutToolbar.Visibility != Visibility.Visible)
        {
            return;
        }

        double currentX = LayoutToolbarTransform.X;

        var slide = new DoubleAnimation(currentX, 240, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        var fade = new DoubleAnimation(LayoutToolbar.Opacity, 0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) =>
        {
            if (!_layoutEditing)
            {
                LayoutToolbar.Visibility = Visibility.Collapsed;
                LayoutToolbarTransform.X = 240;
                LayoutToolbar.BeginAnimation(OpacityProperty, null);
                LayoutToolbar.Opacity = 1;
            }
        };

        LayoutToolbarTransform.BeginAnimation(
            TranslateTransform.XProperty,
            slide,
            HandoffBehavior.SnapshotAndReplace);

        LayoutToolbar.BeginAnimation(
            OpacityProperty,
            fade,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void LayoutToolbarDone_Click(object sender, RoutedEventArgs e)
    {
        SetLayoutEditing(false);
    }

    private void LayoutToolbarReset_Click(object sender, RoutedEventArgs e)
    {
        ResetLayout();
    }

    private void ResetLayout()
    {
        _settings.Layout.Clear();
        SaveSettings();
        ApplyChromeLayout();
        ShowToast(I18n.T("Layout.ResetToast"));
    }

    private string BuildPageLabel(PageSlice slice, int pageCount)
    {
        if (!string.IsNullOrEmpty(slice.Group))
        {
            string group = LocalizeGroup(slice.Group);
            return slice.GroupPages > 1
                ? I18n.F("Pager.GroupPageLabel", group, slice.GroupPage, slice.GroupPages)
                : group;
        }

        return pageCount <= 1
            ? I18n.T("Pager.OnePage")
            : I18n.F("Pager.PageLabel", _pageIndex + 1, pageCount);
    }

    private static string LocalizeGroup(string group)
    {
        string key = "Group." + group;
        string text = I18n.T(key);
        return string.Equals(text, key, StringComparison.Ordinal) ? group : text;
    }

    private List<PageSlice> BuildPages(int capacity)
    {
        var pages = new List<PageSlice>();

        if (_settings.GroupMode == GroupMode.None)
        {
            for (int i = 0; i < _filteredItems.Count; i += capacity)
            {
                var items = _filteredItems.Skip(i).Take(capacity).ToList();
                pages.Add(new PageSlice { Items = items, GroupTotal = _filteredItems.Count });
            }

            return pages;
        }

        List<IGrouping<string, DesktopItem>> groups = _filteredItems.GroupBy(GetGroupName).ToList();

        IEnumerable<IGrouping<string, DesktopItem>> ordered = _settings.GroupMode switch
        {
            GroupMode.Type => groups.OrderBy(group => TypeGroupOrder(group.Key)).ThenBy(group => group.Key),
            GroupMode.Name => groups.OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase),
            GroupMode.Date => groups.OrderBy(group => DateGroupOrder(group.Key)),
            GroupMode.Custom => groups
                .OrderBy(group => CustomGroupOrder(group.Key))
                .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase),
            _ => groups
        };

        foreach (IGrouping<string, DesktopItem> group in ordered)
        {
            List<DesktopItem> items = group.ToList();
            int groupPages = Math.Max(1, (items.Count + capacity - 1) / capacity);

            for (int page = 0; page < groupPages; page++)
            {
                pages.Add(new PageSlice
                {
                    Group = group.Key,
                    Items = items.Skip(page * capacity).Take(capacity).ToList(),
                    GroupPage = page + 1,
                    GroupPages = groupPages,
                    GroupTotal = items.Count
                });
            }
        }

        return pages;
    }

    private string GetGroupName(DesktopItem item) => _settings.GroupMode switch
    {
        GroupMode.Type => GetTypeGroup(item),
        GroupMode.Name => GetNameGroup(item),
        GroupMode.Date => GetDateGroup(item),
        GroupMode.Custom => GetCustomGroupName(item),
        _ => string.Empty
    };

    private string GetCustomGroupName(DesktopItem item)
    {
        string key = PathKey(item.FullPath);

        foreach (CustomGroup group in _settings.CustomGroups)
        {
            if (group.Items.Contains(key))
            {
                return group.Name;
            }
        }

        foreach (CustomGroup group in _settings.CustomGroups)
        {
            if (!group.Excluded.Contains(key) &&
                group.Matches(item.Name, item.IsFolder))
            {
                return group.Name;
            }
        }

        return I18n.T("Group.Ungrouped");
    }

    private bool IsItemInCustomGroup(CustomGroup group, DesktopItem item) =>
        string.Equals(
            GetCustomGroupName(item),
            group.Name,
            StringComparison.OrdinalIgnoreCase);

    private int CustomGroupOrder(string name)
    {
        for (int i = 0; i < _settings.CustomGroups.Count; i++)
        {
            if (string.Equals(_settings.CustomGroups[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static string GetTypeGroup(DesktopItem item)
    {
        if (item.IsFolder)
        {
            return "Folders";
        }

        return Path.GetExtension(item.Name).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico" or ".psd" or ".tif" or ".tiff" => "Images",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" or ".flv" or ".m4v" => "Videos",
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" => "Audio",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".xz" or ".bz2" or ".iso" => "Archives",
            ".doc" or ".docx" or ".pdf" or ".txt" or ".md" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".csv" or ".rtf" or ".odt" => "Documents",
            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".lnk" => "Programs",
            _ => "Other"
        };
    }

    private static int TypeGroupOrder(string name) => name switch
    {
        "Folders" => 0,
        "Documents" => 1,
        "Images" => 2,
        "Videos" => 3,
        "Audio" => 4,
        "Archives" => 5,
        "Programs" => 6,
        _ => 7
    };

    private static string GetNameGroup(DesktopItem item)
    {
        string name = item.DisplayName.TrimStart('.');
        if (name.Length == 0)
        {
            return "#";
        }

        char first = char.ToUpperInvariant(name[0]);
        if (char.IsDigit(first))
        {
            return "#";
        }

        return char.IsLetter(first) ? first.ToString() : "ÃƒÆ’Ã‚Â¢ÃƒÂ¢Ã¢â‚¬Å¡Ã‚Â¬Ãƒâ€šÃ‚Â¦";
    }

    private static string GetDateGroup(DesktopItem item)
    {
        DateTime today = DateTime.Today;
        DateTime date = item.Modified.Date;

        if (date >= today)
        {
            return "Today";
        }

        if (date >= today.AddDays(-1))
        {
            return "Yesterday";
        }

        if (date >= today.AddDays(-7))
        {
            return "This week";
        }

        if (date >= today.AddDays(-31))
        {
            return "This month";
        }

        return date >= today.AddDays(-366) ? "This year" : "Earlier";
    }

    private static int DateGroupOrder(string name) => name switch
    {
        "Today" => 0,
        "Yesterday" => 1,
        "This week" => 2,
        "This month" => 3,
        "This year" => 4,
        _ => 5
    };

    private void ResizeTimer_Tick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        RecalculateGrid();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized)
        {
            return;
        }

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        if (_shortcutHook is not null)
        {
            _shortcutHook.OwnerActive = true;
        }

        if (!_initializingSettings)
        {
            UpdateDesktopIconsUi();
        }

        if (!_cleanedUp)
        {
            DesktopHost.RaiseAboveDesktop(new WindowInteropHelper(this).Handle);
        }

        if (!IsKeyboardFocusWithin && !_settingsOpen && !_groupsOpen &&
            StyleOverlay.Visibility != Visibility.Visible && !_cleanedUp)
        {
            PageList.Focus();
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_shortcutHook is not null)
        {
            _shortcutHook.OwnerActive = false;
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)    {
        _isExiting = true;
        Cleanup();
    }

    private void Cleanup()
    {
        if (_cleanedUp)
        {
            return;
        }

        _cleanedUp = true;
        _shortcutHook?.Dispose();
        _shortcutHook = null;
        _horizontalWheelHook?.Dispose();
        _horizontalWheelHook = null;

        if (_zOrderHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_zOrderHook);
            _zOrderHook = IntPtr.Zero;
        }

        _prefetchCts?.Cancel();
        _chromeTimer.Stop();
        _embedTimer.Stop();
        _desktopZOrderTimer.Stop();
        _wheelStepTimer.Stop();
        _desktopService.DesktopChanged -= OnDesktopChanged;
        _desktopService.Dispose();
        _iconService.Dispose();

        Application.Current.SessionEnding -= OnSessionEnding;

        try
        {
            // Exiting always brings the native desktop back, even if the icons were
            // hidden before this session started.
            _desktopIconsService.SetHidden(false);
        }
        catch (Exception ex)
        {
            AppLog.Write(ex, "Could not restore desktop icons on exit");
        }

        DisposeTray();
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(propertyName);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// One visible page: a slice of a group (or of the whole list when grouping is off).
/// </summary>
internal sealed class PageSlice
{
    public string Group { get; init; } = string.Empty;
    public List<DesktopItem> Items { get; init; } = new();
    public int GroupPage { get; init; } = 1;
    public int GroupPages { get; init; } = 1;
    public int GroupTotal { get; init; }
}




