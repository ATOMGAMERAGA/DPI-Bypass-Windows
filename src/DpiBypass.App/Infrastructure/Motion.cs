using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using Panel = System.Windows.Controls.Panel;
using Point = System.Windows.Point;

namespace DpiBypass.App.Infrastructure;

/// <summary>
/// Everything in the window that moves, except the greeting.
/// </summary>
/// <remarks>
/// <para>
/// A style says where something should be - <c>infra:Motion.X="20"</c> - and this takes it
/// there. A trigger can set these like any other property, so no style needs a storyboard
/// for the way in and a second one for the way back, and a change that arrives halfway
/// through another starts from what is on screen.
/// </para>
/// <para>
/// One switch covers all of it. With motion off, or with the window out of sight, every
/// value is simply set: the same picture without the way there, and no clock left running.
/// </para>
/// <para>
/// Nothing here holds a value after it has arrived. A storyboard's default is to keep hold
/// of the property it animated, which beats any later setter: a ring that had faded out
/// once could never be shown by a plain setter again.
/// </para>
/// </remarks>
public static class Motion
{
    /// <summary>Cards of a page that arrive one after another; the rest come with the last.</summary>
    private const int Staggered = 4;

    private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(16);

    /// <summary>
    /// How much of a page or a new line of text is there from its first frame. From nothing,
    /// every change of page showed an empty window first, and that reads as a flicker.
    /// </summary>
    private const double Faint = 0.35;

    private static bool _wanted = true;
    private static bool _onScreen;
    private static int _paused;

    /// <summary>What the user and Windows want, whatever the window is doing.</summary>
    public static bool Wanted
    {
        get => _wanted;
        set
        {
            _wanted = value;
            EnabledChanged?.Invoke();
        }
    }

    /// <summary>
    /// Whether the window is being looked at. Off until its first frame, so a launch is
    /// never slower for being pretty.
    /// </summary>
    public static bool OnScreen
    {
        get => _onScreen;
        set
        {
            _onScreen = value;
            EnabledChanged?.Invoke();
        }
    }

    public static bool Enabled => Wanted && OnScreen && _paused == 0;

    private static event Action? EnabledChanged;

    /// <summary>Changes everything at once while it runs: a new palette must not fade in patches.</summary>
    public static void Paused(Action action)
    {
        _paused++;
        try
        {
            action();
        }
        finally
        {
            _paused--;
        }
    }

    // ---- Where something is ----

    /// <summary>Sideways offset, in units of the layout.</summary>
    public static readonly DependencyProperty XProperty = Register("X", 0d,
        (element, to) => Animate(Own(element).Move, TranslateTransform.XProperty, element, to, "Motion.Micro", "Motion.EaseOut"));

    public static readonly DependencyProperty AngleProperty = Register("Angle", 0d,
        (element, to) => Animate(Own(element).Turn, RotateTransform.AngleProperty, element, to, "Motion.Content", "Motion.EaseOut"));

    /// <summary>Size around the middle. Growing past its place settles; shrinking does not bounce.</summary>
    public static readonly DependencyProperty ScaleProperty = Register("Scale", 1d, (element, to) =>
    {
        var scale = Own(element).Scale;
        var easing = to > scale.ScaleX && scale.ScaleX < 0.7 ? "Motion.Overshoot" : "Motion.EaseOut";
        Animate(scale, ScaleTransform.ScaleXProperty, element, to, "Motion.Micro", easing);
        Animate(scale, ScaleTransform.ScaleYProperty, element, to, "Motion.Micro", easing);
    });

    /// <summary>Opacity.</summary>
    public static readonly DependencyProperty FadeProperty = Register("Fade", 1d,
        (element, to) => Animate(element, UIElement.OpacityProperty, element, to, "Motion.Micro", "Motion.EaseOut"));

    /// <summary>Width. This one lays out again on every frame, so it is for very small things.</summary>
    public static readonly DependencyProperty ExtentProperty = Register("Extent", double.NaN,
        (element, to) => Animate(element, FrameworkElement.WidthProperty, element, to, "Motion.Content", "Motion.EaseOut"));

    public static readonly DependencyProperty BackgroundProperty = Register<Brush?>("Background", null,
        (element, to) => Recolour(element, element is Control ? Control.BackgroundProperty : Border.BackgroundProperty, to));

    public static readonly DependencyProperty BorderBrushProperty = Register<Brush?>("BorderBrush", null,
        (element, to) => Recolour(element, Border.BorderBrushProperty, to));

    public static readonly DependencyProperty FillProperty = Register<Brush?>("Fill", null,
        (element, to) => Recolour(element, Shape.FillProperty, to));

    public static readonly DependencyProperty StrokeProperty = Register<Brush?>("Stroke", null,
        (element, to) => Recolour(element, Shape.StrokeProperty, to));

    // ---- Something that happened ----

    /// <summary>A page: its cards rise into place one after another when it is opened.</summary>
    public static readonly DependencyProperty EntranceProperty = Register("Entrance", false, (element, on) =>
    {
        element.Loaded -= OnPageOpened;
        if (on)
        {
            element.Loaded += OnPageOpened;
        }
    });

    /// <summary>
    /// Something that is only sometimes there. It fades in when it appears, from this far
    /// below its place; from above when the number is negative.
    /// </summary>
    public static readonly DependencyProperty RevealProperty = Register("Reveal", double.NaN, (element, from) =>
    {
        element.IsVisibleChanged -= OnAppeared;
        if (!double.IsNaN(from))
        {
            element.IsVisibleChanged += OnAppeared;
        }
    });

    /// <summary>
    /// The words an element shows: new ones rise into place instead of swapping. A live
    /// figure that only counts on simply changes, or it would blink once a second.
    /// </summary>
    public static readonly DependencyProperty WordsProperty = DependencyProperty.RegisterAttached(
        "Words", typeof(object), typeof(Motion), new PropertyMetadata(null, (sender, e) =>
        {
            if (sender is FrameworkElement element && Moves(element) && Wording(e.OldValue) != Wording(e.NewValue))
            {
                Rise(element, 4, TimeSpan.Zero, Length("Motion.Content"), Faint);
            }
        }));

    /// <summary>The symbol an element shows: a new one lands with a small settling step.</summary>
    public static readonly DependencyProperty SymbolProperty = Register<object?>("Symbol", null, (element, _) =>
    {
        if (!Moves(element))
        {
            return;
        }

        var scale = Own(element).Scale;
        foreach (var axis in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            scale.BeginAnimation(axis, Between(0.6, 1, "Motion.State", "Motion.Overshoot"));
        }
    });

    /// <summary>One wave that leaves a circle and is gone.</summary>
    public static readonly DependencyProperty WaveProperty = Register("Wave", false, (element, on) =>
    {
        if (!on || !Moves(element))
        {
            return;
        }

        var scale = Own(element).Scale;
        foreach (var axis in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            scale.BeginAnimation(axis, Between(0.94, 1.22, "Motion.Wave", "Motion.EaseOut"));
        }

        element.BeginAnimation(UIElement.OpacityProperty, Between(0.55, 0, "Motion.Wave", "Motion.EaseOut"));
    });

    /// <summary>A circle that draws itself once, from the top, when this becomes true.</summary>
    public static readonly DependencyProperty DrawProperty = Register("Draw", false, (element, on) =>
    {
        if (!on || element is not Ellipse circle || !Moves(circle) || circle.StrokeThickness <= 0)
        {
            return;
        }

        // Dashes are counted in stroke widths.
        var around = Math.PI * (circle.ActualWidth - circle.StrokeThickness) / circle.StrokeThickness + 1;
        Own(circle).Turn.Angle = -90;
        circle.StrokeDashArray = [around, around];
        var drawing = Between(around, 0, "Motion.Draw", "Motion.EaseInOut");
        drawing.Completed += (_, _) => circle.ClearValue(Shape.StrokeDashArrayProperty);
        circle.BeginAnimation(Shape.StrokeDashOffsetProperty, drawing);
    });

    /// <summary>
    /// Turns for as long as this is true. It stands still while nobody can see it, and it
    /// slows to a stop instead of jumping back to where it started.
    /// </summary>
    public static readonly DependencyProperty SpinProperty = Register("Spin", false, (element, on) =>
    {
        if (element.GetValue(SpinnerProperty) is not Spinner spinner)
        {
            if (!on)
            {
                return;
            }

            element.SetValue(SpinnerProperty, spinner = new Spinner(element));
        }

        spinner.Update();
    });

    /// <summary>
    /// Runs sideways over this distance and starts over, for as long as it is not nought.
    /// What it draws has to repeat after that distance. Like <see cref="SpinProperty"/>, it
    /// stands still while nobody can see it.
    /// </summary>
    public static readonly DependencyProperty StreamProperty = Register("Stream", 0d, (element, distance) =>
    {
        if (element.GetValue(StreamerProperty) is not Streamer streamer)
        {
            if (distance == 0)
            {
                return;
            }

            element.SetValue(StreamerProperty, streamer = new Streamer(element));
        }

        streamer.Update();
    });

    private static readonly DependencyProperty StreamerProperty = DependencyProperty.RegisterAttached(
        "Streamer", typeof(Streamer), typeof(Motion));

    private static readonly DependencyProperty SpinnerProperty = DependencyProperty.RegisterAttached(
        "Spinner", typeof(Spinner), typeof(Motion));

    private static readonly DependencyProperty OwnProperty = DependencyProperty.RegisterAttached(
        "Own", typeof(Transforms), typeof(Motion));

    public static double GetX(DependencyObject element) => (double)element.GetValue(XProperty);
    public static void SetX(DependencyObject element, double value) => element.SetValue(XProperty, value);
    public static double GetAngle(DependencyObject element) => (double)element.GetValue(AngleProperty);
    public static void SetAngle(DependencyObject element, double value) => element.SetValue(AngleProperty, value);
    public static double GetScale(DependencyObject element) => (double)element.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject element, double value) => element.SetValue(ScaleProperty, value);
    public static double GetFade(DependencyObject element) => (double)element.GetValue(FadeProperty);
    public static void SetFade(DependencyObject element, double value) => element.SetValue(FadeProperty, value);
    public static double GetExtent(DependencyObject element) => (double)element.GetValue(ExtentProperty);
    public static void SetExtent(DependencyObject element, double value) => element.SetValue(ExtentProperty, value);
    public static Brush? GetBackground(DependencyObject element) => (Brush?)element.GetValue(BackgroundProperty);
    public static void SetBackground(DependencyObject element, Brush? value) => element.SetValue(BackgroundProperty, value);
    public static Brush? GetBorderBrush(DependencyObject element) => (Brush?)element.GetValue(BorderBrushProperty);
    public static void SetBorderBrush(DependencyObject element, Brush? value) => element.SetValue(BorderBrushProperty, value);
    public static Brush? GetFill(DependencyObject element) => (Brush?)element.GetValue(FillProperty);
    public static void SetFill(DependencyObject element, Brush? value) => element.SetValue(FillProperty, value);
    public static Brush? GetStroke(DependencyObject element) => (Brush?)element.GetValue(StrokeProperty);
    public static void SetStroke(DependencyObject element, Brush? value) => element.SetValue(StrokeProperty, value);
    public static bool GetEntrance(DependencyObject element) => (bool)element.GetValue(EntranceProperty);
    public static void SetEntrance(DependencyObject element, bool value) => element.SetValue(EntranceProperty, value);
    public static double GetReveal(DependencyObject element) => (double)element.GetValue(RevealProperty);
    public static void SetReveal(DependencyObject element, double value) => element.SetValue(RevealProperty, value);
    public static object? GetWords(DependencyObject element) => element.GetValue(WordsProperty);
    public static void SetWords(DependencyObject element, object? value) => element.SetValue(WordsProperty, value);
    public static object? GetSymbol(DependencyObject element) => element.GetValue(SymbolProperty);
    public static void SetSymbol(DependencyObject element, object? value) => element.SetValue(SymbolProperty, value);
    public static bool GetWave(DependencyObject element) => (bool)element.GetValue(WaveProperty);
    public static void SetWave(DependencyObject element, bool value) => element.SetValue(WaveProperty, value);
    public static bool GetDraw(DependencyObject element) => (bool)element.GetValue(DrawProperty);
    public static void SetDraw(DependencyObject element, bool value) => element.SetValue(DrawProperty, value);
    public static bool GetSpin(DependencyObject element) => (bool)element.GetValue(SpinProperty);
    public static void SetSpin(DependencyObject element, bool value) => element.SetValue(SpinProperty, value);
    public static double GetStream(DependencyObject element) => (double)element.GetValue(StreamProperty);
    public static void SetStream(DependencyObject element, double value) => element.SetValue(StreamProperty, value);

    /// <summary>Scrolls a page to a place, and marks what was asked for once it is there.</summary>
    public static void GoTo(ScrollViewer page, FrameworkElement target)
    {
        // Where it will be, not where a page that is still arriving has it right now.
        var top = target.TranslatePoint(default, page).Y - 8;
        for (DependencyObject? at = target; at is not null && !ReferenceEquals(at, page); at = VisualTreeHelper.GetParent(at))
        {
            top -= (at.GetValue(OwnProperty) as Transforms)?.Move.Y ?? 0;
        }

        Travel(page, page.VerticalOffset + top);
        if (Moves(page) && target is Border card && Application.Current.TryFindResource("AppAccentBrush") is SolidColorBrush accent
            && card.BorderBrush is SolidColorBrush edge)
        {
            var brush = new SolidColorBrush(edge.Color);
            card.BorderBrush = brush;
            var glow = new ColorAnimation(accent.Color, edge.Color, Length("Motion.Glow")) { EasingFunction = Easing("Motion.EaseIn"), FillBehavior = FillBehavior.Stop };
            // Back to the style's own brush, which follows the palette.
            glow.Completed += (_, _) => card.ClearValue(Border.BorderBrushProperty);
            brush.BeginAnimation(SolidColorBrush.ColorProperty, glow);
        }
    }

    /// <summary>
    /// Scrolls just far enough to show something that has grown past the bottom edge, and
    /// never so far that its beginning leaves at the top.
    /// </summary>
    public static void Show(ScrollViewer page, FrameworkElement target)
    {
        var top = target.TranslatePoint(default, page).Y - 8;
        var missing = top + target.ActualHeight + 24 - page.ViewportHeight;
        if (missing > 0 && top > 0)
        {
            Travel(page, page.VerticalOffset + Math.Min(missing, top));
        }
    }

    private static void Travel(ScrollViewer page, double place)
    {
        var to = Math.Clamp(place, 0, page.ScrollableHeight);
        if (!Moves(page))
        {
            page.ScrollToVerticalOffset(to);
            return;
        }

        var travel = Between(page.VerticalOffset, to, "Motion.Travel", "Motion.EaseInOut");
        travel.Completed += (_, _) => page.ScrollToVerticalOffset(to);
        page.BeginAnimation(OffsetProperty, travel);
    }

    private static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached(
        "Offset", typeof(double), typeof(Motion), new PropertyMetadata(0d, (element, e) =>
        {
            // The end of the animation puts the property back to nothing; that is not a place to go.
            if (element is ScrollViewer page && (double)e.NewValue > 0)
            {
                page.ScrollToVerticalOffset((double)e.NewValue);
            }
        }));

    private static void OnPageOpened(object sender, RoutedEventArgs e)
    {
        if (!Enabled || !ReferenceEquals(sender, e.OriginalSource))
        {
            return;
        }

        var page = (sender as ScrollViewer)?.Content ?? sender;
        if (page is not Panel panel)
        {
            return;
        }

        var order = 0;
        foreach (var card in panel.Children.OfType<FrameworkElement>().Where(child => child.Visibility == Visibility.Visible))
        {
            Rise(card, 10, Beat * Math.Min(order++, Staggered), Length("Motion.Entrance"), Faint);
        }
    }

    private static void OnAppeared(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Not loaded: the page around it is what is being opened, and that has its own way in.
        if (sender is FrameworkElement element && Moves(element))
        {
            Rise(element, GetReveal(element), TimeSpan.Zero, Length("Motion.Content"));
        }
    }

    private static void Rise(FrameworkElement element, double from, TimeSpan wait, Duration length, double faint = 0)
    {
        var end = wait + length.TimeSpan;
        var settled = element.GetAnimationBaseValue(UIElement.OpacityProperty) is double opacity ? opacity : 1;
        element.BeginAnimation(UIElement.OpacityProperty, Path(faint * settled, settled));
        if (from != 0)
        {
            Own(element).Move.BeginAnimation(TranslateTransform.YProperty, Path(from, 0));
        }

        // Held at its start through the wait, or the card would show, vanish and come back.
        DoubleAnimationUsingKeyFrames Path(double start, double stop) => new()
        {
            FillBehavior = FillBehavior.Stop,
            Duration = end,
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(start, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new DiscreteDoubleKeyFrame(start, KeyTime.FromTimeSpan(wait)),
                new EasingDoubleKeyFrame(stop, KeyTime.FromTimeSpan(end), Easing("Motion.EaseOut")),
            },
        };
    }

    private static bool Moves(FrameworkElement element) => Enabled && element is { IsLoaded: true, IsVisible: true };

    private static void Animate(IAnimatable on, DependencyProperty property, FrameworkElement element, double to, string length, string easing)
    {
        var from = (double)((DependencyObject)on).GetValue(property);
        // Set, not SetCurrentValue: that one does not outlive the end of an animation, and
        // the property fell back to its default. A switch slid on and then back again, and
        // whatever had faded out came back lit.
        ((DependencyObject)on).SetValue(property, to);
        var moves = Moves(element) && !double.IsNaN(from) && !double.IsNaN(to);
        on.BeginAnimation(property, moves ? Between(from, to, length, easing) : null);
    }

    private static DoubleAnimation Between(double from, double to, string length, string easing)
        => new(from, to, Length(length)) { EasingFunction = Easing(easing), FillBehavior = FillBehavior.Stop };

    private static void Recolour(FrameworkElement element, DependencyProperty property, Brush? to)
    {
        if (!Moves(element) || to is not SolidColorBrush target
            || element.GetValue(property) is not SolidColorBrush current)
        {
            element.SetValue(property, to);
            return;
        }

        var (from, goal) = (Whole(current), Whole(target));
        // Transparent is white with nothing of it: fading through that would flash.
        if (from.A == 0) from = Color.FromArgb(0, goal.R, goal.G, goal.B);
        var end = goal.A == 0 ? Color.FromArgb(0, from.R, from.G, from.B) : goal;

        var brush = new SolidColorBrush(end);
        element.SetValue(property, brush);
        var fade = new ColorAnimation(from, end, Length("Motion.Fast")) { FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            // The shared brush again, unless something newer has taken its place.
            if (ReferenceEquals(element.GetValue(property), brush))
            {
                element.SetValue(property, to);
            }
        };
        brush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
    }

    private static string Wording(object? text)
        => string.Concat((text?.ToString() ?? string.Empty).Where(c => !char.IsDigit(c) && c is not (',' or '.')));

    private static Color Whole(SolidColorBrush brush)
    {
        var colour = brush.Color;
        colour.A = (byte)Math.Round(colour.A * brush.Opacity);
        return colour;
    }

    /// <summary>
    /// The element's own transforms. Made here and never in a style: one in a setter is
    /// frozen and shared by every element it touches, and animating it throws.
    /// </summary>
    private static Transforms Own(FrameworkElement element)
    {
        if (element.GetValue(OwnProperty) is Transforms own)
        {
            return own;
        }

        own = new Transforms(new ScaleTransform(), new RotateTransform(), new TranslateTransform());
        element.SetValue(OwnProperty, own);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = new TransformGroup { Children = { own.Scale, own.Turn, own.Move } };
        return own;
    }

    private static Duration Length(string key)
        => Application.Current?.TryFindResource(key) is Duration { HasTimeSpan: true } length ? length : TimeSpan.FromMilliseconds(160);

    private static IEasingFunction? Easing(string key) => Application.Current?.TryFindResource(key) as IEasingFunction;

    private static DependencyProperty Register<T>(string name, T initial, Action<FrameworkElement, T> changed)
        => DependencyProperty.RegisterAttached(name, typeof(T), typeof(Motion), new PropertyMetadata(initial, (sender, e) =>
        {
            if (sender is FrameworkElement element)
            {
                changed(element, (T)e.NewValue);
            }
        }));

    private sealed record Transforms(ScaleTransform Scale, RotateTransform Turn, TranslateTransform Move);

    private sealed class Streamer
    {
        private readonly FrameworkElement _element;
        private bool _running;

        public Streamer(FrameworkElement element)
        {
            _element = element;
            element.IsVisibleChanged += (_, _) => Update();
            element.Loaded += (_, _) => Update();
            element.Unloaded += (_, _) => Update();
            // For the life of the window, like the card this is for.
            EnabledChanged += Update;
        }

        public void Update()
        {
            var distance = GetStream(_element);
            var wanted = distance != 0 && Moves(_element);
            if (wanted == _running) return;
            _running = wanted;
            Own(_element).Move.BeginAnimation(TranslateTransform.XProperty, wanted
                ? new DoubleAnimation(0, distance, Length("Motion.Stream")) { RepeatBehavior = RepeatBehavior.Forever }
                : null);
        }
    }

    private sealed class Spinner
    {
        private readonly FrameworkElement _element;
        private bool _turning;

        public Spinner(FrameworkElement element)
        {
            _element = element;
            element.IsVisibleChanged += (_, _) => Update();
            element.Loaded += (_, _) => Update();
            element.Unloaded += (_, _) => Update();
            // For the life of the window, like the ring this is for.
            EnabledChanged += Update;
        }

        public void Update()
        {
            var turn = Own(_element).Turn;
            var wanted = GetSpin(_element);
            if (wanted && Moves(_element))
            {
                if (_turning) return;
                _turning = true;
                var from = turn.Angle % 360;
                turn.Angle = 0;
                turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(from, from + 360, Length("Motion.RingSpin"))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                });
            }
            else if (_turning)
            {
                _turning = false;
                var at = turn.Angle;
                turn.BeginAnimation(RotateTransform.AngleProperty,
                    Moves(_element) ? Between(at, at + 60, "Motion.State", "Motion.EaseOut") : null);
            }
        }
    }
}
