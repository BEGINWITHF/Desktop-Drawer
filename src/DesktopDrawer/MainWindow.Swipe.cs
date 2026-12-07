using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopDrawer.Helpers;
using DesktopDrawer.Models;

namespace DesktopDrawer;

public partial class MainWindow
{
    /// <summary>Finger travel that starts a preview, so a tap never moves a page.</summary>
    private const double PageSwipeStartUnits = 20.0;

    /// <summary>Finger travel that moves one full page.</summary>
    private const double PageSwipeFullUnits = 4000.0;

    /// <summary>Maximum page offset at the first/last page.</summary>
    private const double PageSwipeEdgeLimit = 60.0;

    /// <summary>
    /// After a gesture ends, Windows may keep emitting the inertia tail. Ignore
    /// it for a moment so one physical swipe cannot start a second page.
    /// </summary>
    private const long PageSwipeCooldownMilliseconds = 220;

    private readonly SwipeMotionTracker _pageSwipeMotion = new();
    private readonly DispatcherTimer _pageSwipeEndTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(120)
    };
    private bool _pageSwipeActive;
    private bool _pageSwipeSettling;
    private bool _pageSwipeEdge;
    private int _pageSwipeOrigin;
    private int _pageSwipeDirection;
    private double _pageSwipeWidth;
    private double _pageSwipeStartTravel;
    private int _pageSwipeToken;
    private HashSet<string>? _pageSwipeSelection;
    private long _pageSwipeIgnoreUntil;
    private long _pageSwipeStartedAt;
    private double _pageSwipeEndVelocity;
    private double _pageSwipeVisualPosition;
    private long _pageSwipeLastFrameAt;
    private bool _pageSwipeRendering;

    /// <summary>
    /// Feeds one horizontal touchpad delta into the continuous page preview.
    /// The first few units only arm the gesture; after that the live page and a
    /// snapshot of the previous page follow the finger one-to-one.
    /// </summary>
    private void HandleTouchpadSwipeDelta(double delta, long timestamp)
    {
        long now = Environment.TickCount64;
        long eventTime = timestamp > 0 ? timestamp : now;

        if (_cleanedUp || _pageCount <= 1 || _pageSwipeSettling ||
            now < _pageSwipeIgnoreUntil)
        {
            return;
        }

        if (!_pageSwipeActive)
        {
            _pageSwipeStartTravel += delta;
            if (Math.Abs(_pageSwipeStartTravel) < PageSwipeStartUnits)
            {
                return;
            }

            int direction = _pageSwipeStartTravel > 0 ? 1 : -1;
            double initialTravel = _pageSwipeStartTravel;
            _pageSwipeStartTravel = 0;

            if (TryBeginPageSwipe(direction, initialTravel, eventTime))
            {
                RestartPageSwipeEndTimer();
                return;
            }

            if (IsAtPageEdge(direction))
            {
                BeginEdgeSwipe(direction, initialTravel, eventTime);
                RestartPageSwipeEndTimer();
            }

            return;
        }

        _pageSwipeMotion.Push(delta, eventTime);
        StartPageSwipeRender();
        RestartPageSwipeEndTimer();
    }

    private void RestartPageSwipeEndTimer()
    {
        _pageSwipeEndTimer.Stop();

        if (_pageSwipeActive && !_touchpadContacts.FingersDown)
        {
            // A touchpad without usable contact messages still needs a gesture
            // end. A short quiet period is the same boundary the old wheel
            // fallback used, so the inertia tail cannot keep the preview alive.
            _pageSwipeEndTimer.Start();
        }
    }

    private void PageSwipeEndTimer_Tick(object? sender, EventArgs e)
    {
        _pageSwipeEndTimer.Stop();

        if (_pageSwipeActive && !_touchpadContacts.FingersDown)
        {
            EndPageSwipe();
        }
    }

    private void OnTouchpadContactsPressed()
    {
        _pageSwipeEndTimer.Stop();

        // A real new contact starts a new gesture, so drop the inertia latch.
        _pageSwipeIgnoreUntil = 0;

        if (!_pageSwipeActive)
        {
            _pageSwipeStartTravel = 0;
        }
    }

    private void OnTouchpadContactsReleased()
    {
        _pageSwipeEndTimer.Stop();

        if (_pageSwipeActive)
        {
            EndPageSwipe();
        }
    }

    private bool IsAtPageEdge(int direction)
    {
        return direction < 0
            ? _pageIndex <= 0
            : _pageIndex >= _pageCount - 1;
    }

    private bool TryBeginPageSwipe(int direction, double initialTravel, long eventTime)
    {
        if (_pageSwipeActive || _pageSwipeSettling || _pageCount <= 1)
        {
            return false;
        }

        int target = _pageIndex + direction;
        if (target < 0 || target >= _pageCount)
        {
            return false;
        }

        // Starting a preview calls UpdatePage, which must not rebuild the page
        // set underneath the gesture. The first layout and settings changes
        // leave that to the normal page path.
        int capacity = Math.Max(1, Columns * Rows);
        if (_pages.Count == 0 || _pagesCapacity != capacity)
        {
            return false;
        }

        double width = PageList.ActualWidth;
        double height = PageList.ActualHeight;
        if (width < 40 || height < 40)
        {
            return false;
        }

        // Capture the page that is about to leave before switching the list to
        // the target page. The snapshot sits above the list and both are moved
        // by the gesture from here on.
        _pageAnimationToken++;
        PageList.BeginAnimation(OpacityProperty, null);
        PageList.Opacity = 1;
        PageList.IsHitTestVisible = true;

        PageSnapshotIncomingImage.BeginAnimation(TranslateTransform.XProperty, null);
        PageSnapshotIncomingImage.Visibility = Visibility.Collapsed;
        PageSnapshotIncomingImage.Source = null;

        BitmapSource? outgoing = CapturePageBitmap();
        if (outgoing is null)
        {
            return false;
        }

        _pageSwipeActive = true;
        _pageSwipeEdge = false;
        _pageSwipeOrigin = _pageIndex;
        _pageSwipeDirection = direction;
        _pageSwipeWidth = width;
        _pageSwipeSelection = PageList.SelectedItems
            .Cast<DesktopItem>()
            .Select(item => item.FullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pageSwipeMotion.Reset();
        _pageSwipeMotion.Push(initialTravel, eventTime);
        _pageSwipeStartedAt = Environment.TickCount64;
        _pageSwipeVisualPosition = initialTravel;
        StartPageSwipeRender();
        AppLog.Write(
            $"Swipe start: page {_pageSwipeOrigin}->{target} dir={direction} " +
            $"travel={initialTravel:0.0} contacts={_touchpadContacts.FingersDown}");

        _pageIndex = target;
        _pagerUpdateSuspended = true;
        UpdatePage(rebuildPages: false);
        _pagerUpdateSuspended = false;
        PageList.UpdateLayout();

        // Render the incoming page once as well. During the gesture both sides
        // are bitmaps, so no item container is measured or drawn per frame.
        BitmapSource? incoming = CapturePageBitmap();
        if (incoming is null)
        {
            _pageSwipeActive = false;
            _pageSwipeSelection = null;
            _pageIndex = _pageSwipeOrigin;
            UpdatePage(rebuildPages: false);
            ApplyPagerPageState(_pages[_pageIndex], _pageCount);
            PageList.Opacity = 1;
            PageList.IsHitTestVisible = true;
            return false;
        }

        // The pager starts its own spring at the same moment as the icon slide.
        ApplyPagerPageState(_pages[_pageIndex], _pageCount);

        PageSnapshotImage.Source = outgoing;
        PageSnapshotImage.Width = width;
        PageSnapshotImage.Height = height;
        PageSnapshotImage.Visibility = Visibility.Visible;

        PageSnapshotIncomingImage.Source = incoming;
        PageSnapshotIncomingImage.Width = width;
        PageSnapshotIncomingImage.Height = height;
        PageSnapshotIncomingImage.Visibility = Visibility.Visible;

        TranslateTransform imageTransform = EnsureImageTransform(PageSnapshotImage);
        imageTransform.BeginAnimation(TranslateTransform.XProperty, null);
        imageTransform.X = 0;

        TranslateTransform incomingTransform = EnsureImageTransform(PageSnapshotIncomingImage);
        incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        incomingTransform.X = direction * width;

        TranslateTransform pageTransform = EnsurePageTransform();
        pageTransform.BeginAnimation(TranslateTransform.XProperty, null);
        pageTransform.X = 0;

        PageList.Opacity = 0;
        PageList.IsHitTestVisible = false;
        PageList.CacheMode = null;

        UpdatePageSwipeVisual();
        return true;
    }

    private void BeginEdgeSwipe(int direction, double initialTravel, long eventTime)
    {
        if (_pageSwipeActive || _pageSwipeSettling)
        {
            return;
        }

        _pageSwipeActive = true;
        _pageSwipeEdge = true;
        _pageSwipeDirection = direction;
        _pageSwipeWidth = PageList.ActualWidth;
        _pageSwipeMotion.Reset();
        _pageSwipeMotion.Push(initialTravel, eventTime);
        _pageSwipeStartedAt = Environment.TickCount64;
        _pageSwipeVisualPosition = initialTravel;
        StartPageSwipeRender();

        PageList.IsHitTestVisible = false;
        UpdatePageSwipeVisual();
    }

    private void UpdatePageSwipeVisual()
    {
        if (!_pageSwipeActive)
        {
            return;
        }

        TranslateTransform pageTransform = EnsurePageTransform();

        if (_pageSwipeEdge)
        {
            // The page resists as it runs out of pages, then springs back.
            double position = _pageSwipeVisualPosition;
            double sign = Math.Sign(position);
            double offset = sign * RubberBand(Math.Abs(position));
            pageTransform.X = -offset;
            return;
        }

        double progress = Math.Clamp(
            _pageSwipeVisualPosition / PageSwipeFullUnits,
            0.0,
            1.0);

        TranslateTransform outgoingTransform = EnsureImageTransform(PageSnapshotImage);
        outgoingTransform.X = -_pageSwipeDirection * _pageSwipeWidth * progress;

        TranslateTransform incomingTransform = EnsureImageTransform(PageSnapshotIncomingImage);
        incomingTransform.X = _pageSwipeDirection * _pageSwipeWidth * (1.0 - progress);
    }

    /// <summary>
    /// Windows can deliver a touchpad pan in a few large chunks. Ease the
    /// rendered position toward the latest chunk on every frame so the page
    /// moves continuously instead of jumping between reports.
    /// </summary>
    private void StartPageSwipeRender()
    {
        if (_pageSwipeRendering)
        {
            return;
        }

        _pageSwipeRendering = true;
        _pageSwipeLastFrameAt = 0;
        CompositionTarget.Rendering += PageSwipeRender;
    }

    private void StopPageSwipeRender()
    {
        if (!_pageSwipeRendering)
        {
            return;
        }

        _pageSwipeRendering = false;
        CompositionTarget.Rendering -= PageSwipeRender;
    }

    private void PageSwipeRender(object? sender, EventArgs e)
    {
        if (!_pageSwipeActive)
        {
            StopPageSwipeRender();
            return;
        }

        long now = Environment.TickCount64;
        double dt = _pageSwipeLastFrameAt == 0
            ? 1.0 / 60.0
            : (now - _pageSwipeLastFrameAt) / 1000.0;
        _pageSwipeLastFrameAt = now;
        dt = Math.Clamp(dt, 0.001, 0.05);

        double target = _pageSwipeMotion.Position;
        double alpha = 1.0 - Math.Exp(-dt / 0.035);
        _pageSwipeVisualPosition += (target - _pageSwipeVisualPosition) * alpha;

        if (Math.Abs(target - _pageSwipeVisualPosition) < 0.5)
        {
            _pageSwipeVisualPosition = target;
        }

        UpdatePageSwipeVisual();
    }

    private void EndPageSwipe()
    {
        if (!_pageSwipeActive)
        {
            return;
        }

        _pageSwipeActive = false;
        _pageSwipeSettling = true;
        _pageSwipeEndTimer.Stop();
        StopPageSwipeRender();
        _pageSwipeIgnoreUntil = Environment.TickCount64 + PageSwipeCooldownMilliseconds;
        int token = ++_pageSwipeToken;

        // Include the idle time after the last delta when computing velocity.
        _pageSwipeMotion.Push(0, Environment.TickCount64);

        double velocity = _pageSwipeMotion.Velocity;
        long elapsed = Environment.TickCount64 - _pageSwipeStartedAt;
        if (Math.Abs(velocity) < 0.1 && elapsed > 0)
        {
            // The hook can batch a pan into one burst with a single timestamp.
            // Fall back to the average speed of the gesture so the settle still
            // starts with the finger's momentum.
            velocity = _pageSwipeMotion.Position / (elapsed / 1000.0);
        }

        _pageSwipeEndVelocity = velocity;

        if (_pageSwipeEdge)
        {
            AnimateEdgeSwipeSettle(token);
            return;
        }

        // The projected end is what makes a short, fast flick commit even when
        // the fingers did not travel half the page. A reversal must not commit:
        // the projection has to point the same way as the gesture.
        double projected = _pageSwipeMotion.ProjectedEnd;
        bool commit = Math.Sign(projected) == _pageSwipeDirection &&
                      Math.Abs(projected) >= PageSwipeFullUnits * 0.4;
        AppLog.Write(
            $"Swipe end: pos={_pageSwipeMotion.Position:0.0} " +
            $"vel={velocity:0.0} " +
            $"proj={projected:0.0} commit={commit} " +
            $"contacts={_touchpadContacts.FingersDown}");
        AnimatePageSwipeSettle(commit, token);
    }

    private void AnimatePageSwipeSettle(bool commit, int token)
    {
        TranslateTransform outgoingTransform = EnsureImageTransform(PageSnapshotImage);
        TranslateTransform incomingTransform = EnsureImageTransform(PageSnapshotIncomingImage);

        double outgoingFrom = outgoingTransform.X;
        double incomingFrom = incomingTransform.X;
        double outgoingTo = commit ? -_pageSwipeDirection * _pageSwipeWidth : 0;
        double incomingTo = commit ? 0 : _pageSwipeDirection * _pageSwipeWidth;

        double incomingDistance = incomingFrom - incomingTo;
        double incomingVelocity =
            -_pageSwipeDirection * _pageSwipeWidth *
            (_pageSwipeEndVelocity / PageSwipeFullUnits);
        double velocityRatio = Math.Abs(incomingDistance) > 1
            ? Math.Clamp(incomingVelocity / incomingDistance, -30, 30)
            : 0;

        var ease = CreatePageSpring(0.24, velocityRatio);
        var duration = TimeSpan.FromMilliseconds(240);

        var outgoingAnimation = new DoubleAnimation(outgoingFrom, outgoingTo, duration)
        {
            EasingFunction = ease
        };
        var incomingAnimation = new DoubleAnimation(incomingFrom, incomingTo, duration)
        {
            EasingFunction = ease
        };

        if (Math.Abs(outgoingFrom - outgoingTo) < 0.5 &&
            Math.Abs(incomingFrom - incomingTo) < 0.5)
        {
            // The gesture already reached the target; do not hold input for an
            // invisible animation.
            CompletePageSwipeSettle(commit, token, outgoingTransform, incomingTransform);
            return;
        }

        incomingAnimation.Completed += (_, _) =>
        {
            CompletePageSwipeSettle(commit, token, outgoingTransform, incomingTransform);
        };

        outgoingTransform.BeginAnimation(
            TranslateTransform.XProperty,
            outgoingAnimation,
            HandoffBehavior.SnapshotAndReplace);
        incomingTransform.BeginAnimation(
            TranslateTransform.XProperty,
            incomingAnimation,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void CompletePageSwipeSettle(
        bool commit,
        int token,
        TranslateTransform outgoingTransform,
        TranslateTransform incomingTransform)
    {
        if (token != _pageSwipeToken)
        {
            return;
        }

        outgoingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        outgoingTransform.X = 0;
        incomingTransform.X = 0;

        if (!commit)
        {
            // The bitmaps still cover the window while the list switches
            // back, so the cancelled page never flashes on screen.
            _pageIndex = _pageSwipeOrigin;
            UpdatePage(
                restoreSelection: _pageSwipeSelection,
                rebuildPages: false);
        }

        HidePageSwipeSnapshot();
        PageList.Opacity = 1;
        PageList.IsHitTestVisible = true;
        _pageSwipeSelection = null;
        _pageSwipeSettling = false;
        _pageSwipeMotion.Reset();
    }

    private void AnimateEdgeSwipeSettle(int token)
    {
        TranslateTransform pageTransform = EnsurePageTransform();
        double from = pageTransform.X;

        var ease = CreatePageSpring(0.22);

        var animation = new DoubleAnimation(
            from,
            0,
            TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = ease
        };

        animation.Completed += (_, _) =>
        {
            if (token != _pageSwipeToken)
            {
                return;
            }

            pageTransform.BeginAnimation(TranslateTransform.XProperty, null);
            pageTransform.X = 0;
            PageList.IsHitTestVisible = true;
            _pageSwipeSettling = false;
            _pageSwipeMotion.Reset();
        };

        pageTransform.BeginAnimation(
            TranslateTransform.XProperty,
            animation,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void HidePageSwipeSnapshot()
    {
        PageSnapshotImage.Visibility = Visibility.Collapsed;
        PageSnapshotImage.Source = null;

        TranslateTransform imageTransform = EnsureImageTransform(PageSnapshotImage);
        imageTransform.BeginAnimation(TranslateTransform.XProperty, null);
        imageTransform.X = 0;

        PageSnapshotIncomingImage.Visibility = Visibility.Collapsed;
        PageSnapshotIncomingImage.Source = null;

        TranslateTransform incomingTransform = EnsureImageTransform(PageSnapshotIncomingImage);
        incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
        incomingTransform.X = 0;
    }

    /// <summary>
    /// Cancels an in-flight preview when the page set changes or another page
    /// command wins. The current page is left in place; the caller updates it.
    /// </summary>
    private void CancelPageSwipe()
    {
        if (!_pageSwipeActive && !_pageSwipeSettling)
        {
            return;
        }

        _pageSwipeActive = false;
        _pageSwipeSettling = false;
        _pageSwipeEndTimer.Stop();
        StopPageSwipeRender();
        _pageSwipeIgnoreUntil = Environment.TickCount64 + PageSwipeCooldownMilliseconds;
        _pageSwipeToken++;
        _pageSwipeStartTravel = 0;
        _pageSwipeSelection = null;
        _pageSwipeMotion.Reset();

        if (PageList.RenderTransform is TranslateTransform pageTransform)
        {
            pageTransform.BeginAnimation(TranslateTransform.XProperty, null);
            pageTransform.X = 0;
        }

        HidePageSwipeSnapshot();
        PageList.Opacity = 1;
        PageList.IsHitTestVisible = true;
    }

    private static double RubberBand(double distance)
    {
        return PageSwipeEdgeLimit * distance / (distance + PageSwipeEdgeLimit);
    }

    /// <summary>
    /// niri's default workspace switch spring: critically damped with
    /// stiffness 1000. The WPF easing is evaluated over <paramref name="seconds"/>.
    /// </summary>
    private static SpringEase CreatePageSpring(double seconds, double velocityRatio = 0)
    {
        return new SpringEase
        {
            Stiffness = 1000,
            Damping = 2 * Math.Sqrt(1000),
            Seconds = seconds,
            InitialVelocityRatio = velocityRatio,
            EasingMode = EasingMode.EaseIn
        };
    }
}
