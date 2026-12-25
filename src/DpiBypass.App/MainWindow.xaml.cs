using System.Globalization;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DpiBypass.App.Infrastructure;
using DpiBypass.App.ViewModels;
using DpiBypass.Core.Config;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Network;
using DpiBypass.Core.Startup;

namespace DpiBypass.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeManager? _theme;
    private AppearanceMode _appearance = AppearanceMode.Mica;
    private bool _backdropActive;
    private bool _backdropSuppressed;
    private nint _backdropHandle;
    private bool _scrollPending;
    private bool _exiting;
    private bool _detached;
    private bool _contentRenderedSeen;
    private bool _presenting;
    private Action? _drawn;
    private AppearanceMode? _startWith;

    public MainWindow(MainViewModel viewModel, ThemeManager? theme)
    {
        _viewModel = viewModel;
        _theme = theme;

        StartupTrace.Mark("MainWindow ctor · InitializeComponent başladı");
        InitializeComponent();
        StartupTrace.Mark("MainWindow ctor · InitializeComponent bitti");
        DataContext = viewModel;
        FitScreen();

#pragma warning disable WPF0001 // Fluent theming is still marked experimental.
        ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001

        if (_theme is not null)
        {
            _theme.ThemeChanged += OnThemeChanged;
            _theme.PersonalisationChanged += OnPersonalisationChanged;
        }

        ((INotifyCollectionChanged)_viewModel.VisibleLogLines).CollectionChanged += OnLogLinesChanged;
        _viewModel.WelcomeFinished += OnWelcomeFinished;
        NavigationTabs.PreviewMouseLeftButtonDown += OnNavigationPressed;

        // Away in the notification area or shrunk to a taskbar button, the only thing the
        // counter timer produces is formatted text nobody can see. Protection and the
        // network watch are untouched - this covers presentation and nothing else - and
        // coming back re-reads at once so the window is current the moment it is on
        // screen. Off until the window is actually shown, because a launch that goes
        // straight to the notification area never shows it at all.
        IsVisibleChanged += OnWindowVisibilityChanged;
        _viewModel.SetPresentationActive(false);

        Loaded += OnWindowLoaded;
        AddHandler(Expander.ExpandedEvent, new RoutedEventHandler(OnFoldedOut));
        AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => UsedOnBackdrop |= _backdropActive), handledEventsToo: true);
        Readiness = WindowReadiness.Created;
        StartupTrace.Mark("MainWindow ctor bitti");
    }

    /// <summary>
    /// No larger than the screen. A laptop at 150 % has 670 units of height to give, and a
    /// centred window that wants more loses its title bar above the top edge.
    /// </summary>
    private void FitScreen()
    {
        var area = SystemParameters.WorkArea;
        if (area.Width < 320 || area.Height < 240)
        {
            return;
        }

        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
    }

    public event Action? CloseToTrayRequested;

    public event Action? ExitRequested;

    /// <summary>Raised on the UI thread the first time a frame reaches the screen.</summary>
    public event Action? FirstFrameRendered;

    /// <summary>
    /// Raised when the window starts or stops being on screen, with which of the two it is.
    /// </summary>
    /// <remarks>
    /// Put away in the notification area and shrunk to a taskbar button are the same
    /// event as far as anybody outside is concerned, and both are what "the app is in the
    /// background" means to the person watching Task Manager.
    /// </remarks>
    public event Action<bool>? PresentationChanged;

    private void SelectValorantRttRegion_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        try
        {
            if (!ValorantHudLatencySource.TryBringGameToForeground())
            {
                MessageBox.Show(
                    "VALORANT penceresi bulunamadı. Oyunu açıp Network RTT sayacını görünür yaptıktan sonra yeniden dene.",
                    "Network RTT alanı",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var selector = new LatencyRegionSelectorWindow();

            if (selector.ShowDialog() == true && selector.SelectedRegion is { IsValid: true } region)
            {
                _viewModel.SetValorantCaptureRegion(region);
            }
        }
        finally
        {
            Show();
            Activate();
        }
    }

    /// <summary>
    /// How far this window has actually got. The only value that means the user can
    /// see something is <see cref="WindowReadiness.Rendered"/>.
    /// </summary>
    public WindowReadiness Readiness { get; private set; } = WindowReadiness.None;

    /// <summary>Whether the client area is currently handed to the compositor.</summary>
    public bool BackdropActive => _backdropActive;

    /// <summary>
    /// Whether a button in this window was pressed while the compositor was painting it.
    /// Somebody who does that can see the window.
    /// </summary>
    public bool UsedOnBackdrop { get; private set; }

    /// <summary>The appearance the user asked for, whatever this machine could deliver.</summary>
    public AppearanceMode Appearance => _appearance;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        Readiness = WindowReadiness.SourceInitialized;
        StartupTrace.Mark($"SourceInitialized · HWND=0x{new WindowInteropHelper(this).Handle:X}");

        // Only the title bar's light/dark rendering here. The material itself is a
        // separate, later decision: see ApplyAppearance. Unless this is not the first time.
        WindowBackdrop.UpdateTitleBarTheme(this, _theme?.IsDark ?? false);
        if (_startWith is { } appearance && !_backdropSuppressed)
        {
            // Once: a handle rebuilt later gets what the user has picked by then.
            _startWith = null;
            Dress(appearance);
        }

        _drawn = WindowBackdrop.PaintUntilDrawn(this, _backdropActive);
    }

    /// <summary>
    /// Has the material there from the first frame, for a machine this window has been seen on
    /// before.
    /// </summary>
    /// <remarks>
    /// The first launch shows a plain frame and asks for the material afterwards, for the
    /// reasons given at <see cref="ApplyAppearance"/>. Every launch after that went through
    /// the same change of colour for nothing: blue, a paler blue, then the material.
    /// </remarks>
    public void StartWith(AppearanceMode appearance) => _startWith = appearance;

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);

        if (Readiness < WindowReadiness.Rendered)
        {
            StartupTrace.Mark($"Activated · hazırlık={Readiness}");
        }
    }

    /// <summary>
    /// The first real frame. Everything that treats the window as successful hangs off
    /// this, and nothing hangs off <c>Show()</c> returning.
    /// </summary>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);

        if (!_contentRenderedSeen)
        {
            // Traced whether or not it is the signal that won the race, because "did
            // ContentRendered arrive at all" is the first question anybody reading a
            // startup log about a missing window needs answered.
            _contentRenderedSeen = true;
            StartupTrace.Mark("ContentRendered");
        }

        _drawn?.Invoke();
        _drawn = null;
        MarkRendered("ContentRendered");
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (Readiness < WindowReadiness.Loaded)
        {
            Readiness = WindowReadiness.Loaded;
        }

        StartupTrace.Mark("Loaded");

        // Loaded only ever fires on a window that has been shown, so this subscription
        // is scoped to a window that is genuinely on its way up.
        CompositionTarget.Rendering += OnComposition;
    }

    /// <summary>
    /// The corroborating first-frame signal: WPF composing a frame while this window is
    /// visible and has a real size.
    /// </summary>
    /// <remarks>
    /// <c>ContentRendered</c> is the primary signal and the right one, but the whole
    /// startup now hangs off first-frame confirmation, and hanging it off exactly one
    /// event would trade the old failure for a new one - a window that is perfectly fine
    /// and never confirmed would be put through recovery it does not need. This is an
    /// independent witness: the render loop ran, with this window visible and laid out.
    /// Whichever arrives first ends the wait, and both unsubscribe immediately, so a
    /// per-frame handler never outlives the frame it was waiting for.
    /// </remarks>
    private void OnComposition(object? sender, EventArgs e)
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        MarkRendered("CompositionTarget.Rendering");
    }

    private void MarkRendered(string signal)
    {
        CompositionTarget.Rendering -= OnComposition;

        if (Readiness >= WindowReadiness.Rendered)
        {
            // Shown again after being hidden. The first frame is already accounted for.
            return;
        }

        Readiness = WindowReadiness.Rendered;
        Motion.OnScreen = _presenting;
        StartupTrace.Mark($"ilk kare çizildi · {signal}");

        try
        {
            FirstFrameRendered?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("İlk kare bildirimi işlenemedi", ex);
        }
    }

    /// <summary>
    /// Asks Windows for the material the user picked, if it is safe to ask for it here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called only once the window has been confirmed on screen, and that ordering is the
    /// fix rather than a detail. Turning a material on means telling WPF to stop painting
    /// the client area, because the compositor is going to paint it instead - so when the
    /// compositor does not, the window becomes a transparent hole with the controls
    /// floating in it. Doing that during <c>OnSourceInitialized</c>, as this used to, put
    /// the failure in front of the very first frame: the app's first ever window was the
    /// one at risk of being invisible, on a machine where nobody had seen the app before
    /// and had no reason to look in the notification area.
    /// </para>
    /// <para>
    /// Now the first frame is always opaque and always drawn by WPF. The material is a
    /// second step applied to a window already proved reachable, and it is dropped again
    /// the moment anything about it is in doubt.
    /// </para>
    /// <para>
    /// A request the user made themselves also clears a suppression an earlier watchdog
    /// put in place. Without that, one bad launch - a slow first frame, a second shortcut
    /// double-clicked while the window was already up - left the machine flat for good,
    /// with nothing in the interface able to undo it.
    /// </para>
    /// </remarks>
    public BackdropOutcome ApplyAppearance(AppearanceMode appearance, bool userInitiated = false)
    {
        _appearance = appearance;

        if (userInitiated)
        {
            _backdropSuppressed = false;
        }

        if (Readiness < WindowReadiness.Rendered)
        {
            // Deferred, not dropped: the confirmation path calls back here.
            return WindowBackdrop.Last;
        }

        if (_backdropSuppressed)
        {
            GoFlat("bu oturumda kapatıldı");
            return WindowBackdrop.Last;
        }

        return Dress(appearance);
    }

    private BackdropOutcome Dress(AppearanceMode appearance)
    {
        _appearance = appearance;

        try
        {
            var outcome = WindowBackdrop.Apply(this, appearance, _theme?.IsDark ?? false);
            _backdropActive = outcome.Applied;
            _backdropHandle = outcome.Applied ? new WindowInteropHelper(this).Handle : nint.Zero;

            if (outcome.Applied)
            {
                MaterialSurfaces.Show(this);
            }
            else
            {
                RestoreOpaqueBackground();
            }

            AppLog.Info($"Pencere görünümü · {WindowBackdrop.Explain()}");
            _viewModel.ReportAppearance(outcome);
            return outcome;
        }
        catch (Exception ex)
        {
            _backdropActive = false;
            _backdropHandle = nint.Zero;
            RestoreOpaqueBackground();
            AppLog.Error("Pencere arka planı uygulanamadı", ex);
            return WindowBackdrop.Last;
        }
    }

    /// <summary>
    /// Takes the client area back off the compositor for the rest of the session and
    /// paints it here.
    /// </summary>
    /// <remarks>
    /// The escape hatch for the one failure that cannot be detected from inside this
    /// process: DWM accepting the backdrop request and then not drawing the material.
    /// Nothing Windows will answer distinguishes that from a window that is being drawn
    /// perfectly, so the recovery is driven by the user - a second launch of an app whose
    /// window this process believes is already in front of them - and by the visibility
    /// watchdog. Suppressed rather than merely removed, so nothing turns it back on later
    /// in the same session except the user asking for it in Settings.
    /// </remarks>
    public void DisableBackdrop(string reason)
    {
        _backdropSuppressed = true;
        GoFlat(reason);
    }

    private void GoFlat(string reason)
    {
        try
        {
            WindowBackdrop.Remove(this);
        }
        catch (Exception ex)
        {
            AppLog.Error("Pencere arka planı kaldırılamadı", ex);
        }

        var wasActive = _backdropActive;
        _backdropActive = false;
        _backdropHandle = nint.Zero;
        RestoreOpaqueBackground();
        _viewModel.ReportAppearance(WindowBackdrop.Last);

        if (wasActive)
        {
            AppLog.Warning($"Pencere arka planı düz renge alındı: {reason}.");
        }
    }

    /// <summary>Forces a layout and paint pass. Used only by recovery.</summary>
    public void ForceRedraw()
    {
        try
        {
            InvalidateVisual();
            UpdateLayout();
        }
        catch (Exception ex)
        {
            AppLog.Error("Pencere yeniden çizilemedi", ex);
        }
    }

    /// <summary>
    /// Unhooks everything this window subscribed to and closes it without the
    /// close-to-tray or exit behaviour, so a replacement can be built.
    /// </summary>
    public void CloseForReplacement()
    {
        _exiting = true;
        CloseToTrayRequested = null;
        ExitRequested = null;
        FirstFrameRendered = null;
        PresentationChanged = null;

        try
        {
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Error("Pencere kapatılamadı", ex);
            Detach();
        }
    }

    /// <summary>
    /// Makes sure the client area is being painted by somebody - the compositor or
    /// the window itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A Mica window paints nothing of its own; that is what makes the material
    /// visible. So the instant the material stops being drawn the window becomes a
    /// see-through hole with the controls floating in it, which to anybody who just
    /// double-clicked a shortcut is indistinguishable from the app having failed to
    /// open. Two things cause it and neither reports an error.
    /// </para>
    /// <para>
    /// The first is Windows deciding not to draw it any more - transparency effects
    /// switched off, a high contrast theme, the session moved to Remote Desktop. The
    /// second is subtler: several ordinary WPF property writes rebuild the window
    /// handle, and the replacement handle carries none of the attributes the old one
    /// was given, so the window carries on not painting over a material nobody is
    /// drawing. Raising the window is one of the paths that can do it, which is why
    /// this is checked every time the window is brought to the front as well as on a
    /// timer while it is up.
    /// </para>
    /// </remarks>
    public void EnsureBackgroundIsPainted()
    {
        try
        {
            if (_backdropActive)
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != nint.Zero && handle != _backdropHandle)
                {
                    // New handle: ask for the material again rather than assuming the old
                    // answer still holds.
                    ApplyAppearance(_appearance);
                    return;
                }

                if (WindowBackdrop.DescribeLoss(_appearance) is null)
                {
                    return;
                }

                GoFlat("Windows artık bu malzemeyi çizmiyor");
                return;
            }

            // Not on the compositor. If the machine has since become able to draw what the
            // user asked for - transparency switched back on, the high contrast theme
            // turned off - take it back, rather than leaving them flat until they restart.
            if (!_backdropSuppressed
                && _appearance != AppearanceMode.Plain
                && Readiness >= WindowReadiness.Rendered
                && WindowBackdrop.DescribeLoss(_appearance) is null)
            {
                ApplyAppearance(_appearance);
                return;
            }

            RestoreOpaqueBackground();
        }
        catch (Exception ex)
        {
            AppLog.Error("Pencere arka planı denetlenemedi", ex);
        }
    }

    /// <summary>
    /// Puts the window's own background brush back when nothing else is painting the
    /// client area.
    /// </summary>
    /// <remarks>
    /// A fully transparent brush here is the failure being repaired, not a choice: it
    /// is what the backdrop path leaves behind, and a window carrying it while nobody
    /// draws the material is the see-through hole this whole file guards against.
    /// </remarks>
    private void RestoreOpaqueBackground()
    {
        MaterialSurfaces.Hide(this);

        if (Background is null or SolidColorBrush { Color.A: 0 })
        {
            SetResourceReference(BackgroundProperty, "AppWindowBackgroundBrush");
        }
    }

    /// <summary>Unhooks the subscriptions this window owns. Safe to call twice.</summary>
    private void Detach()
    {
        if (_detached)
        {
            return;
        }

        _detached = true;

        if (_theme is not null)
        {
            _theme.ThemeChanged -= OnThemeChanged;
            _theme.PersonalisationChanged -= OnPersonalisationChanged;
        }

        Loaded -= OnWindowLoaded;
        CompositionTarget.Rendering -= OnComposition;
        _viewModel.WelcomeFinished -= OnWelcomeFinished;
        ((INotifyCollectionChanged)_viewModel.VisibleLogLines).CollectionChanged -= OnLogLinesChanged;
        IsVisibleChanged -= OnWindowVisibilityChanged;
    }

    /// <summary>
    /// Opens the pressed page and leaves the keyboard on its name.
    /// </summary>
    /// <remarks>
    /// Left to itself WPF moves it on to the first control of the page that opens: a caret
    /// starts blinking in a box nobody asked for, and on the status page the next press of
    /// the space bar turns protection off.
    /// </remarks>
    private static void OnNavigationPressed(object sender, MouseButtonEventArgs e)
    {
        // The underlined letter of a name is a piece of text and not a visual.
        for (var at = e.OriginalSource as DependencyObject; at is not null && !ReferenceEquals(at, sender);
            at = at is Visual ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
        {
            if (at is TabItem { IsEnabled: true } item)
            {
                item.SetCurrentValue(TabItem.IsSelectedProperty, true);
                item.Focus();
                e.Handled = true;
                return;
            }
        }
    }

    /// <summary>
    /// Moves the keyboard into the app once the greeting hands the window over.
    /// </summary>
    /// <remarks>
    /// Focus was on a button that has just been collapsed, and WPF leaves it there: a
    /// keyboard user pressing Tab would start from nowhere and a screen reader would
    /// announce nothing. Queued behind the layout pass the collapse causes, because the
    /// rail does not exist as a focusable thing until it has been arranged.
    /// </remarks>
    private void OnWelcomeFinished()
        => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_detached)
            {
                return;
            }

            NavigationTabs.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));

    /// <summary>
    /// The keyboard goes to the question when it appears and back to the app after it.
    /// Behind the greeting's own hand-over, which may be moving it at the same moment.
    /// </summary>
    private void OnUpdatePromptVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_detached) return;
            var target = UpdateOverlay.IsVisible ? (FrameworkElement)UpdateCard : NavigationTabs;
            target.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));

    private void OnThemeChanged(bool isDark)
    {
        WindowBackdrop.UpdateTitleBarTheme(this, isDark);

        if (_backdropActive)
        {
            MaterialSurfaces.Show(this);
        }
        else
        {
            // Re-pointed rather than left alone: the backdrop path replaces this with a
            // local transparent brush, and a window that came back from it has no
            // dynamic reference left to follow the new palette.
            SetResourceReference(BackgroundProperty, "AppWindowBackgroundBrush");
        }
    }

    /// <summary>
    /// Takes the window off the compositor when Windows stops drawing the material.
    /// </summary>
    private void OnPersonalisationChanged() => EnsureBackgroundIsPainted();

    /// <summary>
    /// Keeps the tail of the log in view the way a console would - once per batch of
    /// new lines rather than once per line, and only while the user is actually
    /// reading the tail.
    /// </summary>
    /// <remarks>
    /// <see cref="System.Windows.Controls.ListBox.ScrollIntoView"/> forces a layout
    /// pass, and the engine logs in bursts: opening the driver, measuring a strategy
    /// and rewriting DNS between them produce dozens of lines in a second. One forced
    /// layout each is enough to keep the dispatcher busy for as long as the burst
    /// lasts, and a dispatcher that is never idle is a window that never paints - the
    /// blank rectangle that looks like a hung application. Coalescing to one scroll
    /// per idle moment keeps the behaviour and drops the cost.
    /// <para>
    /// A reader who has scrolled up is reading history; yanking them back down with
    /// every burst makes the page unusable exactly when there is a lot to read. So the
    /// batch scroll fires only when the tail is already on screen (or the list has
    /// never overflowed, which is the same thing). Scrolling back to the bottom is the
    /// user's own action, and the next batch then follows again.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Scrolls the settings page to the section a jump link names.
    /// </summary>
    /// <remarks>
    /// The Traffic Guard section is inside an expander that may be collapsed, and bringing
    /// a collapsed element into view scrolls to wherever its zero-height placeholder sits.
    /// So the expander is opened first, and the scroll is queued behind the layout pass
    /// that opening it causes - otherwise the position is measured against a page that has
    /// not grown yet.
    /// </remarks>
    /// <summary>Opens the page a status-page suggestion is about: "page" or "page:section".</summary>
    private void OnHelpTopic(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string destination }) return;

        var parts = destination.Split(':');
        NavigationTabs.SelectedIndex = int.Parse(parts[0], CultureInfo.InvariantCulture);
        if (parts.Length == 1) return;

        // The page is built when it is first opened, so its sections exist only once the
        // layout that follows has run.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindNamed(this, parts[1]) is { } section) JumpTo(section);
        }));
    }

    private static FrameworkElement? FindNamed(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindNamed(child, name) is { } found) return found;
        }

        return null;
    }

    private void OnJumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FrameworkElement target }) JumpTo(target);
    }

    /// <summary>
    /// Details that unfold below the bottom edge are scrolled into view. Without it a press
    /// on "Ayrıntılar" at the end of the page seemed to do nothing.
    /// </summary>
    private void OnFoldedOut(object sender, RoutedEventArgs e)
    {
        // Only what somebody just pressed: sections opened from elsewhere have their own way.
        if (e.OriginalSource is not Expander { IsKeyboardFocusWithin: true } details) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (PageOf(details) is { } page) Motion.Show(page, details);
        }));
    }

    private static ScrollViewer? PageOf(DependencyObject element)
    {
        DependencyObject? parent = element;
        while (parent is not null and not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        return parent as ScrollViewer;
    }

    private void JumpTo(FrameworkElement target)
    {
        for (var ancestor = VisualTreeHelper.GetParent(target); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            if (ancestor is Expander { IsExpanded: false } expander)
            {
                expander.IsExpanded = true;
            }
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // To the top, not merely into view: a section whose first line shows at the
            // bottom edge does not look like the thing that was asked for.
            if (PageOf(target) is { } page)
            {
                Motion.GoTo(page, target);
            }

            // Focus follows the scroll, so a keyboard user lands in the section rather
            // than having the page move under a caret that is still where it was.
            target.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }));
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        => UpdatePresentationState();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdatePresentationState();
    }

    /// <summary>
    /// Tells the view model, and anybody watching, whether the window is really on screen.
    /// </summary>
    /// <remarks>
    /// A minimised WPF window keeps <see cref="UIElement.IsVisible"/> true, so the
    /// visibility event on its own could not tell a window the user had put away from one
    /// they were reading: shrinking the app to a taskbar button left it formatting
    /// counters every two seconds for a window with no pixels. Both ways out of sight now
    /// report the same thing, and the transition is raised once rather than on every
    /// restore and resize the window manager sends.
    /// </remarks>
    private void UpdatePresentationState()
    {
        if (_detached)
        {
            return;
        }

        var presenting = IsVisible && WindowState != WindowState.Minimized;
        if (presenting == _presenting)
        {
            return;
        }

        _presenting = presenting;
        Motion.OnScreen = presenting && Readiness >= WindowReadiness.Rendered;
        _viewModel.SetPresentationActive(presenting);
        PresentationChanged?.Invoke(presenting);
    }

    private void OnLogLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _scrollPending)
        {
            return;
        }

        _scrollPending = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollPending = false;

            if (LogList.Items.Count == 0 || !UserFollowsLogTail())
            {
                return;
            }

            LogList.ScrollIntoView(LogList.Items[^1]);
        }));
    }

    /// <summary>
    /// Whether the log's last line is on screen, i.e. whether new lines may scroll.
    /// The viewer is looked up per batch rather than cached: the page only realises
    /// its template when first visited, and a template rebuild would strand a cached
    /// reference.
    /// </summary>
    private bool UserFollowsLogTail()
    {
        var viewer = FindDescendantScrollViewer(LogList);

        // Not in the visual tree yet (page never visited): nothing to measure, and
        // the console behaviour the window has always had is the right default.
        if (viewer is null)
        {
            return true;
        }

        // Content that fits has no reading position to protect.
        if (viewer.ExtentHeight <= viewer.ViewportHeight + 1)
        {
            return true;
        }

        return viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ExtentHeight - 12;
    }

    private static System.Windows.Controls.ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.ScrollViewer viewer)
            {
                return viewer;
            }

            var found = FindDescendantScrollViewer(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Records which page the user moved to.
    /// </summary>
    /// <remarks>
    /// <c>SelectionChanged</c> bubbles, so every combo box and list on every page raises
    /// it through this handler as well. Only the rail's own transitions are interesting,
    /// and logging the rest would bury them - hence the source check rather than a
    /// filter on the arguments.
    /// </remarks>
    private void OnNavigationSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, NavigationTabs))
        {
            return;
        }

        var to = e.AddedItems.Count > 0 ? DescribeTab(e.AddedItems[0]) : "-";
        var from = e.RemovedItems.Count > 0 ? DescribeTab(e.RemovedItems[0]) : null;

        AppLog.Info(from is null ? $"Sekme açıldı: {to}" : $"Sekme değişti: {from} → {to}");
    }

    /// <summary>The automation name each navigation item carries, for logs and readers.</summary>
    private static string DescribeTab(object? item) => item is System.Windows.Controls.TabItem tab
        && System.Windows.Automation.AutomationProperties.GetName(tab) is { Length: > 0 } name
        ? name
        : "?";

    private void OnExitClicked(object sender, RoutedEventArgs e)
    {
        _exiting = true;
        ExitRequested?.Invoke();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _viewModel.MinimiseToTrayOnClose)
        {
            // Closing the window is not the same as ending protection; the engine keeps
            // running and the tray icon stays the way back in.
            e.Cancel = true;
            CloseToTrayRequested?.Invoke();
            return;
        }

        Detach();
        base.OnClosing(e);

        if (!_exiting)
        {
            ExitRequested?.Invoke();
        }
    }
}
