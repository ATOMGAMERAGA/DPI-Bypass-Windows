using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DpiBypass.App.ViewModels;
using DpiBypass.Core.Connection;
using DpiBypass.Core.Logging;
using DpiBypass.Core.Network;
using DpiBypass.Core.Network.SmartQueue;
using DpiBypass.Core.Onboarding;
using DpiBypass.Core.Updates;
using TabControl = System.Windows.Controls.TabControl;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace DpiBypass.App.Infrastructure;

/// <summary>Exercises real WPF layout on the Windows CI runner without running network commands.</summary>
internal static class UiLayoutSelfTest
{
    public static void Run(MainWindow window)
    {
        var tabs = (TabControl)window.FindName("NavigationTabs");
        var originalTab = tabs.SelectedIndex;
        // Frames are of where things end up. What happens on the way is checked by itself.
        var (motionWanted, motionOnScreen) = (Motion.Wanted, Motion.OnScreen);
        Motion.Wanted = false;
        var originalThemeMode = window.ThemeMode;
        var originalWidth = window.Width;
        var originalHeight = window.Height;
        var deferred = tabs.Items.Cast<TabItem>()
            .Where(tab => DeferredTabContent.GetTemplate(tab) is not null).ToArray();
        Require(deferred.Length == 4, "Expected four deferred navigation pages.");
        Require(deferred.All(tab => tab.Content is null), "Unvisited pages were built before the first frame.");
        var realised = new Dictionary<TabItem, object>();
        var palettes = Application.Current.Resources.MergedDictionaries;
        var palette = new ResourceDictionary();
        palettes.Add(palette);
        try
        {
            foreach (var theme in new[] { "Light", "Dark" })
            {
                palette.Source = new Uri($"Theme/{theme}.xaml", UriKind.Relative);
                // Windows' own controls follow the system theme, not this palette. Without
                // this a light frame would show their dark-theme text.
                window.ThemeMode = theme == "Light" ? ThemeMode.Light : ThemeMode.Dark;
                // 760x560 is the window's own minimum, which is what a 1366x768 laptop
                // at 125% text scaling has room for: 614 usable DIP of height. The old
                // minimum of 620 did not fit on that machine at all.
                foreach (var width in new[] { 760d, 820d, 1080d })
                {
                    window.Width = width;
                    window.Height = width switch { 760d => 560d, 820d => 620d, _ => 780d };
                    for (var i = 0; i < tabs.Items.Count; i++)
                    {
                        tabs.SelectedIndex = i;
                        window.UpdateLayout();
                        var tab = (TabItem)tabs.Items[i];
                        Require(tab.Content is FrameworkElement, "Selected page has no controls.");
                        Require(ReferenceEquals(((FrameworkElement)tab.Content).DataContext, window.DataContext),
                            "Page lost its view model.");
                        if (realised.TryGetValue(tab, out var previous))
                            Require(ReferenceEquals(previous, tab.Content), "Revisiting a page recreated its controls.");
                        else
                            realised.Add(tab, tab.Content);

                        // The settings shortcuts use ElementName inside a template's
                        // namescope. Verify they still point to their section controls.
                        foreach (var shortcut in Descendants<Button>(window)
                            .Where(button => button.ReadLocalValue(FrameworkElement.TagProperty)
                                is System.Windows.Data.BindingExpression))
                            Require(shortcut.Tag is FrameworkElement, "Section shortcut lost its target.");

                        // No button is accidentally stretched by a layout bug. The one
                        // control that is deliberately large - the connection ring's
                        // button - is exempt by name rather than by raising the bound for
                        // everything, which would retire the check for the other forty.
                        foreach (var button in Descendants<Button>(window)
                            .Where(b => b.IsVisible && b.Name != "ConnectButton"))
                        {
                            // A help row carries a sentence that wraps in the narrowest window.
                            var limit = ActionButton.GetDescription(button).Length > 0 ? 84 : 64;
                            Require(button.ActualHeight > 0 && button.ActualHeight <= limit,
                                $"Unexpected button height: {button.Content} ({button.ActualHeight})");
                        }
                    }

                    tabs.SelectedIndex = 4; // Settings contains the latency action.
                    window.UpdateLayout();
                    VerifyLatencyProgress(window, $"{theme}-{width:0}");

                    // The two surfaces that are new and cannot be checked by reading
                    // markup: the connection control and the greeting. Both are rendered
                    // at every size and palette, so a review has real frames of them.
                    tabs.SelectedIndex = 0;
                    window.UpdateLayout();
                    VerifyConnectionControl(window);
                    SaveFrame(window, $"status-{theme}-{width:0}");
                    VerifySpeedNotice(window, $"{theme}-{width:0}");

                    tabs.SelectedIndex = 4;
                    window.UpdateLayout();
                    SaveFrame(window, $"settings-{theme}-{width:0}");

                    VerifyMaterial(window, tabs, theme, width);
                    VerifyWelcome(window, $"{theme}-{width:0}");
                    VerifyUpdate(window, $"{theme}-{width:0}");

                    VerifyFont(window);

                    // Every capsule in the window, against real measured heights rather
                    // than against the markup that asked for them.
                    VerifyBadgeShapes(window, $"{theme}-{width:0}");
                }
            }
            VerifyMotion(window, tabs);

            // One page of badges on their own, so the shape can be looked at rather than
            // hunted for in a screenshot of the whole window.
            foreach (var theme in new[] { "Light", "Dark" })
            {
                palette.Source = new Uri($"Theme/{theme}.xaml", UriKind.Relative);
                // Windows' own controls follow the system theme, not this palette. Without
                // this a light frame would show their dark-theme text.
                window.ThemeMode = theme == "Light" ? ThemeMode.Light : ThemeMode.Dark;
                SaveBadgeGallery(theme);
                SavePages(window, tabs, theme);
            }

            AppLog.Info(
                "Arayüz yerleşimi doğrulandı: 6 sekme, 3 pencere boyutu, 2 palet; "
                + "ilerleme alanı sabit, karşılama ve bağlantı denetimi çizildi, "
                + "kapsül rozetleri ölçülen yüksekliğe göre doğrulandı.");
        }
        finally
        {
            Motion.Wanted = motionWanted;
            Motion.OnScreen = motionOnScreen;
            palettes.Remove(palette);
            window.ThemeMode = originalThemeMode;
            window.Width = originalWidth;
            window.Height = originalHeight;
            tabs.SelectedIndex = originalTab;
        }
    }

    /// <summary>
    /// Checks that every badge marked as a capsule is drawn as one.
    /// </summary>
    /// <remarks>
    /// The bug this covers is that WPF does not read a large corner radius the way CSS
    /// does. It clamps each axis on its own and never to <c>min(width, height) / 2</c>, so
    /// "round the ends off" written as a big number draws an ellipse inscribed in the
    /// badge - no straight edge anywhere, and points where the blunt ends should be. The
    /// only radius that is a capsule is half the height the stroke leaves behind, and it
    /// has to follow the measured height because these badges size themselves to their
    /// text. See Infrastructure/PillShape.cs.
    ///
    /// Asserted here, on a laid-out window at three sizes and both palettes, because the
    /// unit tests can only resolve the geometry WPF would produce - they cannot lay a
    /// badge out and read back how tall it turned out to be.
    /// </remarks>
    private static void VerifyBadgeShapes(MainWindow window, string scenario)
    {
        var badges = Descendants<Border>(window)
            .Where(border => PillShape.GetIsPill(border) && border.IsVisible && border.ActualHeight > 0)
            .ToArray();

        Require(badges.Length > 0, $"No capsule badges were laid out at {scenario}.");

        foreach (var badge in badges)
        {
            var radius = badge.CornerRadius;
            var expected = (badge.ActualHeight - badge.BorderThickness.Top) / 2;

            Require(
                Math.Abs(radius.TopLeft - expected) < 0.51,
                $"A capsule {badge.ActualWidth:0.#}x{badge.ActualHeight:0.#} at {scenario} carries "
                    + $"radius {radius.TopLeft:0.##}; a capsule needs {expected:0.##}.");

            // Uniform, or Border takes its complex render path and the corners stop
            // matching each other.
            Require(
                radius.TopLeft == radius.TopRight
                && radius.TopLeft == radius.BottomLeft
                && radius.TopLeft == radius.BottomRight,
                $"A capsule at {scenario} has mismatched corners: {radius}.");

            // A capsule needs somewhere to put its straight edge. A badge narrower than it
            // is tall is a circle at best and an ellipse at worst, whatever radius it has.
            Require(
                badge.ActualWidth >= badge.ActualHeight - 0.51,
                $"A capsule at {scenario} is {badge.ActualWidth:0.#} wide and {badge.ActualHeight:0.#} tall, "
                    + "so it has no straight edge to round off.");
        }
    }

    /// <summary>
    /// The ping card holds still while a run starts, and its detail section still builds.
    /// </summary>
    /// <remarks>
    /// The card is now one switch and three figures; the target pickers, the per-metric
    /// tiles and the manual re-runs moved into the expander below it. So the figures are
    /// what must not move when a run starts, and the moved controls are checked after the
    /// expander is opened - collapsed content has no visual tree to look at.
    /// </remarks>
    private static void VerifyLatencyProgress(MainWindow window, string scenario)
    {
        var panel = (FrameworkElement)FindPageElement(window, "LatencyProgressPanel");
        var slot = (FrameworkElement)FindPageElement(window, "LatencyProgressSlot");
        var figures = (FrameworkElement)FindPageElement(window, "PingFigures");
        var title = (TextBlock)FindPageElement(window, "LatencyProgressLabel");
        var section = (FrameworkElement)FindPageElement(window, "LatencySection");
        var idleHint = (FrameworkElement)FindPageElement(window, "LatencyIdleHint");
        var statusWord = (TextBlock)FindPageElement(window, "PingStatusWord");
        var switchControl = (FrameworkElement)FindPageElement(window, "PingSwitch");

        var oldHintVisibility = idleHint.Visibility;
        var oldVisibility = panel.Visibility;
        var oldText = title.Text;
        var oldStatus = statusWord.Text;
        try
        {
            panel.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Hidden);
            statusWord.SetCurrentValue(TextBlock.TextProperty, "Kapalı");
            window.UpdateLayout();

            var before = figures.TranslatePoint(new Point(), section);
            var figuresSize = figures.RenderSize;
            var slotSize = slot.RenderSize;
            var switchSize = switchControl.RenderSize;
            Require(slotSize.Height is > 0 and <= 80, "Progress slot must remain compact.");
            Require(figuresSize.Height is > 0, "The three figures did not lay out.");

            // A long update and the longest status word must not push the figures down or
            // squeeze the switch.
            idleHint.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            panel.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
            title.SetCurrentValue(TextBlock.TextProperty,
                "Daha iyi bağlantı yolu aranıyor; ağ kartı seçenekleri ve bağlantı kalitesi ölçülüyor…");
            statusWord.SetCurrentValue(TextBlock.TextProperty, "İyileştirme uygulanıyor");
            window.UpdateLayout();

            // Every figure paints with the palette that is loaded now.
            //
            // The gain used to take its colour from a converter, and a converter runs when
            // its binding changes - which a theme swap is not. It therefore kept whichever
            // palette had been loaded when it first ran, and the dark theme got a dash
            // drawn in the light theme's near-black on a near-black tile. Nothing but a
            // rendered frame showed it, so this looks at the brush the element actually
            // holds rather than at the markup that asked for one.
            foreach (var figure in Descendants<TextBlock>(figures).Where(text => text.IsVisible))
            {
                var live = new[] { "AppTextPrimaryBrush", "AppTextSecondaryBrush", "AppSuccessBrush" }
                    .Select(key => Application.Current.TryFindResource(key))
                    .OfType<Brush>()
                    .ToArray();

                Require(
                    live.Any(brush => ReferenceEquals(brush, figure.Foreground)),
                    $"A ping figure at {scenario} paints with a brush that is not in the loaded palette.");
            }

            var after = figures.TranslatePoint(new Point(), section);
            Require(Math.Abs(before.Y - after.Y) < 1, "Starting a run moved the three figures.");
            Require(figures.RenderSize == figuresSize, "The figures row changed size while busy.");
            Require(slot.RenderSize == slotSize, "The progress panel changed size.");
            Require(switchControl.RenderSize == switchSize, "The switch changed size while busy.");

            // Open the details and make sure everything that moved in there still builds -
            // its templates and StaticResource references are only resolved on expansion.
            var details = Descendants<Expander>(section).First();
            details.SetCurrentValue(Expander.IsExpandedProperty, true);
            window.UpdateLayout();

            foreach (var name in new[] { "LatencyPrimaryButton", "LatencyResultCards" })
            {
                Require(
                    Descendants<FrameworkElement>(details).Any(element => element.Name == name),
                    $"{name} is not reachable from the details section at {scenario}.");
            }

            var action = Descendants<Button>(details).First(button => button.Name == "LatencyPrimaryButton");
            Require(action.ActualHeight is > 0 and <= 64, "The detail action has an unexpected height.");

            details.SetCurrentValue(Expander.IsExpandedProperty, false);
            section.BringIntoView(new Rect(0, 0, section.ActualWidth, 400));
            window.UpdateLayout();
            SaveFrame(window, scenario);
        }
        finally
        {
            idleHint.SetCurrentValue(UIElement.VisibilityProperty, oldHintVisibility);
            panel.SetCurrentValue(UIElement.VisibilityProperty, oldVisibility);
            title.SetCurrentValue(TextBlock.TextProperty, oldText);
            statusWord.SetCurrentValue(TextBlock.TextProperty, oldStatus);
        }
    }

    private static void VerifyConnectionControl(MainWindow window)
    {
        var shell = (FrameworkElement)window.FindName("AppShell");

        // By name, not by command: the top bar's button carries the same command, and a
        // visual-tree walk reaches it first - it is 38 DIP tall, so a size check would
        // have been measuring the wrong control.
        var button = (Button)FindPageElement(window, "ConnectButton");

        Require(button.ActualWidth > 100 && button.ActualHeight > 100, "The connection button is not the hero control.");

        var anchor = button.TranslatePoint(new Point(), shell);
        Require(anchor.Y > 0, "The connection button is not laid out.");
    }

    /// <summary>
    /// The greeting covers the content area, leaves the window alone, and hands it back.
    /// </summary>
    /// <remarks>
    /// The window's size and position are read before and after. "Covers the content
    /// area" and "takes over the screen" look the same in a description and nothing alike
    /// to somebody who had the window where they wanted it, so the difference is measured
    /// rather than asserted.
    /// </remarks>
    private static void VerifyWelcome(MainWindow window, string scenario)
    {
        var viewModel = (MainViewModel)window.DataContext;
        var shell = (FrameworkElement)window.FindName("AppShell");
        var overlay = (FrameworkElement)window.FindName("WelcomeOverlay");

        var width = window.Width;
        var height = window.Height;
        var left = window.Left;
        var top = window.Top;
        var state = window.WindowState;

        try
        {
            viewModel.BeginWelcome(WelcomeKind.Tour);
            window.UpdateLayout();

            Require(overlay.IsVisible, "The greeting did not appear.");
            Require(!shell.IsVisible, "The app stayed reachable behind the greeting.");
            Require(window.WindowState == state, "The greeting changed the window state.");
            Require(Math.Abs(window.Width - width) < 0.5 && Math.Abs(window.Height - height) < 0.5,
                "The greeting resized the window.");
            Require(double.IsNaN(left) || Math.Abs(window.Left - left) < 0.5, "The greeting moved the window.");
            Require(double.IsNaN(top) || Math.Abs(window.Top - top) < 0.5, "The greeting moved the window.");

            // It fills the content area rather than floating in the middle of it. Measured
            // against the window's own content element: Window.ActualWidth is the outer
            // width, resize frame included, and the client area is several DIP narrower.
            var client = (FrameworkElement)window.Content;
            Require(Math.Abs(overlay.ActualWidth - client.ActualWidth) < 2,
                $"The greeting is {overlay.ActualWidth:0} wide in a {client.ActualWidth:0} content area.");
            Require(overlay.ActualHeight <= client.ActualHeight + 1, "The greeting overflowed the content area.");

            // Usable from the first frame. The entrance animates opacity and a few DIP of
            // travel, and neither may stand between somebody and the way out: the actions
            // are laid out, enabled, and hit-testable before any of it has finished.
            foreach (var name in new[] { "Tanıtımı atla", "Karşılamayı açılışta göster" })
            {
                var action = Descendants<FrameworkElement>(overlay).FirstOrDefault(element =>
                    AutomationProperties.GetName(element) == name);

                Require(action is not null, $"The greeting has no '{name}' control.");
                Require(action!.IsVisible, $"'{name}' is not visible on the first frame.");
                Require(action.IsEnabled, $"'{name}' is not usable on the first frame.");
                Require(action.ActualWidth > 0 && action.ActualHeight > 0,
                    $"'{name}' has not been laid out on the first frame.");
                Require(action.IsHitTestVisible, $"'{name}' cannot be clicked on the first frame.");
            }

            // The light behind the greeting never intercepts a click.
            var glow = (FrameworkElement)window.FindName("WelcomeGlow");
            Require(!glow.IsHitTestVisible, "The greeting's background light is hit-testable.");

            // The card built its template rather than falling back to the raw content.
            // A ContentTemplate that resolves to nothing is silent - the presenter just
            // draws the bound value, which here is the card index, so the greeting shows
            // "0" where the heading belongs. Nothing but looking at it catches that, so
            // this looks: the card has to contain the title the view model is showing.
            var welcomeCard = (ContentControl)window.FindName("WelcomeCard");
            Require(welcomeCard.ContentTemplate is not null, "The greeting's card has no template.");

            var headings = Descendants<TextBlock>(welcomeCard).Select(text => text.Text).ToArray();
            Require(
                headings.Contains(viewModel.WelcomeTitle),
                $"The greeting's card does not show its title. It shows: {string.Join(" | ", headings)}");
            Require(headings.Contains(viewModel.WelcomeBody), "The greeting's card does not show its body.");
            Require(Descendants<FluentIcon>(welcomeCard).Any(), "The greeting's card has no mark.");

            SaveFrame(window, $"welcome-{scenario}");

            // Every card is reachable and none of them overflows the content area.
            for (var card = 0; card < viewModel.WelcomeCards.Count; card++)
            {
                window.UpdateLayout();
                Require(overlay.ActualHeight <= client.ActualHeight + 1, "A greeting card overflowed the window.");
                viewModel.WelcomeNextCommand.Execute(null);
            }

            Require(!overlay.IsVisible, "The greeting did not end on the last card.");
            Require(shell.IsVisible, "The app did not come back after the greeting.");
        }
        finally
        {
            viewModel.BeginWelcome(WelcomeKind.None);
            window.UpdateLayout();

            // Collapsed, which is what stops every storyboard inside it. A greeting that
            // was dismissed, or a window that went to the notification area, must not leave
            // anything animating behind it.
            Require(!overlay.IsVisible, "The greeting is still visible after being dismissed.");
        }
    }

    /// <summary>
    /// The question about a new version, in every stage and size: whole, over the app, and
    /// with its answers in reach.
    /// </summary>
    private static void VerifyUpdate(MainWindow window, string scenario)
    {
        var viewModel = (MainViewModel)window.DataContext;
        var overlay = (FrameworkElement)window.FindName("UpdateOverlay");
        var card = (FrameworkElement)window.FindName("UpdateCard");
        var corner = (FrameworkElement)window.FindName("UpdateButton");
        var update = new AppUpdate(new Version(1, 1, 0, 210), 87_031_808, new string('0', 64),
        [
            "Uygulama artık kendini güncelliyor: yeni sürümü sorar, istersen indirip kurar.",
            "Ping düşürme yeniden yapıldı; hat doluyken yükselen ping'i bütün bilgisayarda düşürür.",
            "Yenilenen arayüz ve yumuşak animasyonlar.",
            "Yönetici izni yalnızca bir kez istenir.",
            "İnternet yokken ne olduğu açıkça yazar; bağlantı gelince koruma kendiliğinden sürer.",
        ]);

        try
        {
            Require(!overlay.IsVisible && !corner.IsVisible, "An update is offered when there is none.");
            // And once with as much to read as a release can have.
            var longest = update with { Notes = [.. Enumerable.Repeat(string.Concat(Enumerable.Repeat("uzun bir satır ", 13)), 8)] };
            var stages = Enum.GetValues<UpdateStage>().Where(stage => stage != UpdateStage.None).Select(stage => (stage, update, stage.ToString()));
            foreach (var (stage, shown, name) in stages.Append((UpdateStage.Available, longest, "longest")))
            {
                viewModel.PreviewUpdate(stage, shown, stage == UpdateStage.Downloading ? 0.42 : 0);
                window.UpdateLayout();
                Require(overlay.IsVisible, $"The update question did not appear when {stage}.");
                Require(corner.IsVisible, $"The update button is missing when {stage}.");

                var place = card.TranslatePoint(new Point(), overlay);
                Require(place.Y >= 0 && place.Y + card.ActualHeight <= overlay.ActualHeight + 0.5
                    && place.X >= 0 && place.X + card.ActualWidth <= overlay.ActualWidth + 0.5,
                    $"The update card does not fit at {scenario} when {stage}.");

                var answers = Descendants<Button>(card).Where(button => button.IsVisible).ToArray();
                Require(answers.Length == (stage == UpdateStage.Installing ? 0 : 2), $"Unexpected answers when {stage}: {answers.Length}.");
                foreach (var answer in answers)
                {
                    var bottom = answer.TranslatePoint(new Point(answer.ActualWidth, answer.ActualHeight), card);
                    Require(answer.IsEnabled && bottom.Y <= card.ActualHeight && bottom.X <= card.ActualWidth,
                        $"'{answer.Content}' is out of reach at {scenario} when {stage}.");
                }

                SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"update-{name}-{scenario}");
            }

            // Hidden, the way back is in the corner.
            viewModel.PreviewUpdate(UpdateStage.Downloading, update, 0.42);
            viewModel.HideUpdateCommand.Execute(null);
            window.UpdateLayout();
            Require(!overlay.IsVisible && corner.IsVisible, "The download cannot be put in the background.");
            SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"update-hidden-{scenario}");
            viewModel.ShowUpdateCommand.Execute(null);
            Require(overlay.IsVisible, "The button in the corner does not open the question.");
        }
        finally
        {
            viewModel.PreviewUpdate(UpdateStage.None);
            window.UpdateLayout();
        }
    }

    /// <summary>
    /// With a material behind the window the cards let it through, and without one they are
    /// solid again. The material itself is painted here: no test machine composes one.
    /// </summary>
    private static void VerifyMaterial(MainWindow window, TabControl tabs, string theme, double width)
    {
        var background = window.Background;
        var section = (Border)FindPageElement(window, "AppearanceSection");
        byte Opacity() => ((SolidColorBrush)section.Background).Color.A;
        Require(Opacity() == 255, "A card on a flat window is see-through.");

        // Mica is one base colour with the wallpaper's hue in it. Two hues make it visible
        // whether a surface lets it through.
        var (from, to) = theme == "Dark"
            ? (Color.FromRgb(0x2A, 0x1E, 0x2E), Color.FromRgb(0x18, 0x26, 0x24))
            : (Color.FromRgb(0xF6, 0xEC, 0xF4), Color.FromRgb(0xEA, 0xF4, 0xF2));
        try
        {
            window.Background = new LinearGradientBrush(from, to, 20);
            MaterialSurfaces.Show(window);
            window.UpdateLayout();
            Require(Opacity() is > 100 and < 200, "The cards hide the window's material.");

            if (width == 1080)
            {
                SaveFrame(window, $"mica-settings-{theme}");
                var page = tabs.SelectedIndex;
                tabs.SelectedIndex = 0;
                window.UpdateLayout();
                SaveFrame(window, $"mica-status-{theme}");
                tabs.SelectedIndex = page;
            }
        }
        finally
        {
            MaterialSurfaces.Hide(window);
            window.Background = background;
            window.UpdateLayout();
        }

        Require(Opacity() == 255, "The cards stayed see-through on a flat window.");
    }

    /// <summary>
    /// Everything is written in the font the app brings, in a weight it brings. A path that
    /// is wrong by one letter would show Windows' own font and no error.
    /// </summary>
    private static void VerifyFont(MainWindow window)
    {
        static void Check(FontFamily family, FontWeight weight, string what)
        {
            // Code and logs are monospaced, and Windows draws its own signs from a font.
            if (family.Source.Contains("Mono") || family.Source.Contains("Icons")) return;
            Require(
                new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal).TryGetGlyphTypeface(out var face)
                    && face.FamilyNames.Values.Contains("Inter")
                    && face.StyleSimulations == StyleSimulations.None,
                $"Not in the app's own font: {what} ({family.Source}, {weight})");
            foreach (var letter in "ğĞşŞıİçÇöÖüÜâîûÂÎÛ₺€–—•·…“”‘’→←↑↓±×%")
            {
                Require(face.CharacterToGlyphMap.ContainsKey(letter), $"The app's font has no {letter}.");
            }
        }

        foreach (var text in Descendants<TextBlock>(window)) Check(text.FontFamily, text.FontWeight, text.Text);
        foreach (var control in Descendants<System.Windows.Controls.Control>(window))
        {
            Check(control.FontFamily, control.FontWeight, control.GetType().Name);
        }

        var tip = new System.Windows.Controls.ToolTip { Content = "ipucu", PlacementTarget = window, IsOpen = true };
        Check(tip.FontFamily, tip.FontWeight, "tooltip");
        tip.IsOpen = false;
        var menu = new System.Windows.Controls.ContextMenu { ItemsSource = new[] { "menü" }, PlacementTarget = window, IsOpen = true };
        Check(menu.FontFamily, menu.FontWeight, "menu");
        menu.IsOpen = false;
        var region = new LatencyRegionSelectorWindow();
        Check(region.FontFamily, region.FontWeight, "region window");
        region.Close();
    }

    /// <summary>The offer to undo Windows' own download limit, before and after it is taken.</summary>
    private static void VerifySpeedNotice(MainWindow window, string scenario)
    {
        var viewModel = (MainViewModel)window.DataContext;
        viewModel.ShowReceiveWindow(Core.Network.ReceiveWindowState.Limited);
        window.UpdateLayout();
        var fix = Descendants<Button>(window).SingleOrDefault(button => button.IsVisible && button.Content is "Düzelt");
        Require(fix is { IsEnabled: true }, "Nothing offers to undo the download limit.");
        SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"speed-notice-{scenario}");

        viewModel.ShowReceiveWindow(Core.Network.ReceiveWindowState.Normal);
        viewModel.KeepSpeedCommand.Execute(null);
        window.UpdateLayout();
        Require(!fix!.IsVisible, "The download limit is still offered once it is gone.");
    }

    private static FrameworkElement FindPageElement(MainWindow window, string name)
        => Descendants<FrameworkElement>(window).Single(element => element.Name == name);

    /// <summary>
    /// Renders the capsule badges on their own, at the text lengths and text scales that
    /// a fixed radius could never have covered.
    /// </summary>
    /// <remarks>
    /// The ends are what went wrong, and in a screenshot of the whole window a badge is
    /// forty pixels across. This puts one of each on a page at a readable size so the
    /// difference between a capsule and an oval is visible without measuring it.
    /// </remarks>
    private static void SaveBadgeGallery(string theme)
    {
        var rows = new StackPanel { Margin = new Thickness(24) };

        foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0 })
        {
            foreach (var text in new[] { "i", "BETA", "Önerilen", "Çok daha uzun bir rozet metni" })
            {
                var badge = new Border
                {
                    Background = (Brush)Application.Current.Resources["AppAccentSoftBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["AppAccentBrush"],
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10 * scale, 2 * scale, 10 * scale, 2 * scale),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 10),
                    Child = new TextBlock
                    {
                        Text = text,
                        FontSize = 11.5 * scale,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)Application.Current.Resources["AppAccentBrush"],
                    },
                };

                PillShape.SetIsPill(badge, true);
                rows.Children.Add(badge);
            }

            // The welcome dots, at rest and current, on the same page.
            var dots = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 18),
            };

            foreach (var width in new[] { 8d, 8d, 22d })
            {
                var dot = new Border
                {
                    Width = width * scale,
                    Height = 8 * scale,
                    Margin = new Thickness(4 * scale, 0, 4 * scale, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = (Brush)Application.Current.Resources[
                        width > 8 ? "AppAccentBrush" : "AppDividerBrush"],
                };

                PillShape.SetIsPill(dot, true);
                dots.Children.Add(dot);
            }

            rows.Children.Add(dots);
        }

        var page = new Border
        {
            Background = (Brush)Application.Current.Resources["AppBackgroundBrush"],
            Child = rows,
        };

        // Measured and arranged off-window: nothing here is ever shown to a user, it only
        // has to be laid out well enough to render.
        page.Measure(new Size(520, double.PositiveInfinity));
        page.Arrange(new Rect(new Point(0, 0), page.DesiredSize));
        page.UpdateLayout();

        SaveVisual(page, page.DesiredSize, $"badges-{theme}");
    }

    /// <summary>
    /// Every page from top to bottom, and the main screen in each state it can be in.
    /// </summary>
    /// <remarks>
    /// The other frames are taken mid-entrance, half faded, and stop at the fold. These are
    /// what a person sees once the window has settled, so a change to the design can be
    /// judged on all of it - including the states that need a driver or a broken network.
    /// </remarks>
    private static void SavePages(MainWindow window, TabControl tabs, string theme)
    {
        var viewModel = (MainViewModel)window.DataContext;
        var shell = (FrameworkElement)window.FindName("AppShell");
        window.Width = 1080;
        window.Height = 780;
        Settle(shell);

        for (var i = 0; i < tabs.Items.Count; i++)
        {
            tabs.SelectedIndex = i;
            window.UpdateLayout();
            foreach (var viewer in Descendants<ScrollViewer>(shell)) Settle(viewer);
            window.UpdateLayout();
            SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"page{i}-{theme}");

            if (((TabItem)tabs.Items[i]).Content is ScrollViewer { Content: FrameworkElement content })
            {
                SaveWhole(content, $"page{i}-{theme}-whole");
            }
        }

        SavePingStates(window, tabs, viewModel, theme);
        SaveSocialAccess(viewModel, theme);
        VerifySmallestWindow(window, tabs, theme);
        VerifyShortcuts(window, tabs);

        tabs.SelectedIndex = 0;
        var help = (FrameworkElement)window.FindName("HelpCard");
        double? helpTop = null;
        foreach (var phase in Enum.GetValues<ConnectionPhase>())
        {
            viewModel.PreviewConnection(phase);
            window.UpdateLayout();

            // The user is looking at this card when they press the button. Whatever stage
            // follows, the page under it stays where it is.
            var top = help.TranslatePoint(new Point(), window).Y;
            helpTop ??= top;
            Require(Math.Abs(top - helpTop.Value) < 1, $"The status page jumped when the connection became {phase}.");

            foreach (var ring in Descendants<System.Windows.Shapes.Ellipse>(shell))
            {
                // The completed ring fades in; show where it ends up.
                if (ring.Name == "ConnectionRingComplete" && phase == ConnectionPhase.Connected) Settle(ring);
            }

            SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"state-{phase}-{theme}");
        }

        viewModel.PreviewConnection(ConnectionPhase.Ready);
        window.UpdateLayout();
    }

    private static void SaveSocialAccess(MainViewModel viewModel, string theme)
    {
        viewModel.SocialAccessCommand.Execute(null);
        var form = Application.Current.Windows.OfType<SocialAccessWindow>().Single();
        form.ThemeMode = theme == "Light" ? ThemeMode.Light : ThemeMode.Dark;
        form.UpdateLayout();
        SaveWhole((FrameworkElement)((ScrollViewer)form.Content).Content, $"social-{theme}");

        // Off, it offers nothing to press but the switch.
        Require(!Descendants<Button>(form).Any(button => button.IsVisible && button.Content is "Başlat"),
            "The experiments can be started while they are switched off.");
        form.Preview(on: true);
        form.UpdateLayout();
        foreach (var box in Descendants<System.Windows.Controls.Control>(form)
            .Where(control => control is System.Windows.Controls.ComboBox or System.Windows.Controls.TextBox))
            Require(AutomationProperties.GetName(box).Length > 0 || box.TemplatedParent is not null, "A field of the experiments has no name.");
        SaveWhole((FrameworkElement)((ScrollViewer)form.Content).Content, $"social-{theme}-open");
        CloseAndWait(form);
        Require(!Application.Current.Windows.OfType<SocialAccessWindow>().Any(), "The experiments' window does not close when it is asked to.");
    }

    /// <summary>Every page in the smallest window: all of it there, and its title readable.</summary>
    private static void VerifySmallestWindow(MainWindow window, TabControl tabs, string theme)
    {
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        for (var i = 0; i < tabs.Items.Count; i++)
        {
            tabs.SelectedIndex = i;
            window.UpdateLayout();
            var item = (TabItem)tabs.Items[i];
            var page = (FrameworkElement)item.Content;
            Require(page is { IsVisible: true, ActualHeight: > 200 }, $"Page {i} is empty in the smallest window.");
            // A page inherits from the navigation item it belongs to: what makes the open
            // page's name stand out must not reach the text on the page.
            Require(System.Windows.Documents.TextElement.GetFontWeight(page) == FontWeights.Normal, $"All of page {i} is written in the navigation's weight.");
            Require(Descendants<AccessText>(tabs).Where(name => name.FontWeight != FontWeights.Normal && name.IsVisible)
                .Select(name => name.Text).SequenceEqual([Descendants<AccessText>(item).First().Text]), $"Not only the name of page {i} stands out while it is open.");
            var title = window.FindResource("PageTitleStyle");
            foreach (var heading in Descendants<TextBlock>(page).Where(text => ReferenceEquals(text.Style, title)))
            {
                Require(heading.ActualHeight < heading.FontSize * 2, $"The title \"{heading.Text}\" is squeezed in the smallest window.");
            }

            SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"small{i}-{theme}");
        }

        window.Width = 1080;
        window.Height = 780;
        window.UpdateLayout();
    }

    /// <summary>The ping card in everything the smart queue can have to say.</summary>
    private static void SavePingStates(MainWindow window, TabControl tabs, MainViewModel viewModel, string theme)
    {
        tabs.SelectedIndex = 4;
        var off = LatencyStatusView.From(false, new LatencyOptimizationResult { Status = LatencyOptimizationStatus.Disabled, StatusLine = string.Empty });
        foreach (var state in Enum.GetValues<SmartQueueState>())
        {
            var measured = state is SmartQueueState.Working or SmartQueueState.Waiting;
            viewModel.PreviewPing(off.WithQueue(new SmartQueueView
            {
                State = state,
                QuietMs = 18,
                NowMs = state == SmartQueueState.Unavailable ? null : 24,
                BusyBeforeMs = measured ? 187 : null,
                BusyAfterMs = measured ? 24 : null,
                MeasuredAt = measured ? DateTimeOffset.UtcNow : null,
            }));
            window.UpdateLayout();
            var card = (FrameworkElement)FindPageElement(window, "LatencySection");
            Settle(card);
            SaveWhole(card, $"ping-{state}-{theme}");
        }

        viewModel.PreviewPing(off);
        window.UpdateLayout();
    }

    /// <summary>
    /// Things move on the way and not a moment longer, and stand still when asked to.
    /// </summary>
    private static void VerifyMotion(MainWindow window, TabControl tabs)
    {
        var viewModel = (MainViewModel)window.DataContext;
        window.Width = 1080;
        window.Height = 780;
        tabs.SelectedIndex = 4;
        window.UpdateLayout();
        var toggle = Descendants<System.Windows.Controls.CheckBox>(window).First(box => box is { IsVisible: true, IsEnabled: true });
        var thumb = Descendants<System.Windows.Shapes.Ellipse>(toggle).Single();
        double Place()
        {
            window.UpdateLayout();
            return thumb.TranslatePoint(new Point(), toggle).X;
        }

        // Only the picture of the switch is moved: the setting behind it stays as it was.
        Motion.OnScreen = true;
        Motion.SetX(thumb, 0);
        var start = Place();
        Motion.SetX(thumb, 20);
        Require(Math.Abs(Place() - start - 20) < 0.01, "With motion off, the switch did not simply move.");

        Motion.Wanted = true;
        var places = new HashSet<double>();
        Motion.SetX(thumb, 0);
        Pump(400, () => places.Add(Place()));
        Require(places.Count > 3, "The switch jumped instead of sliding.");
        Require(Math.Abs(Place() - start) < 0.01, "The switch did not arrive.");

        // And it stays there: what an animation brought somewhere must not fall back when it is over.
        Motion.SetX(thumb, 20);
        Motion.SetExtent(thumb, 9);
        Motion.SetFade(thumb, 0);
        Pump(400, () => { });
        Require(Math.Abs(Place() - start - 20) < 0.01, "The switch slid back after it had arrived.");
        Require(thumb.Width == 9 && thumb.Opacity == 0, "A size or a fade came undone when its animation ended.");
        Motion.SetFade(thumb, 1);
        Pump(400, () => { });
        Require(thumb.Opacity == 1, "What faded out does not come back.");
        foreach (var moved in new[] { Motion.XProperty, Motion.ExtentProperty, Motion.FadeProperty }) thumb.ClearValue(moved);
        foreach (var left in new[] { FrameworkElement.WidthProperty, UIElement.OpacityProperty }) thumb.ClearValue(left);

        // The mark beside a page's name is on the page that is open, and on no other.
        foreach (var page in new[] { 0, 2, 5, 4 })
        {
            tabs.SelectedIndex = page;
            Pump(400, () => { });
            var lit = Descendants<TabItem>(tabs)
                .Where(item => item.Template.FindName("Pill", item) is UIElement { Opacity: > 0.01 })
                .Select(tabs.Items.IndexOf);
            Require(lit.SequenceEqual([page]), $"The navigation marks pages {string.Join(", ", lit)} while page {page} is open.");
        }

        // A press on a page's name opens the page and does not wander into its first control.
        var pressed = (TabItem)tabs.Items[2];
        Descendants<TextBlock>(pressed).First().RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.InputManager.Current.PrimaryMouseDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
        {
            RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent,
        });
        Pump(300, () => { });
        Require(pressed.IsSelected, "A press on a page's name did not open it.");
        Require(System.Windows.Input.FocusManager.GetFocusedElement(window) is TabItem, "Opening a page put the keyboard into it.");

        // Tab goes from a page's name through everything on that page, and back to the name.
        for (var page = 0; page < tabs.Items.Count; page++)
        {
            tabs.SelectedIndex = page;
            Pump(100, () => { });
            var name = (TabItem)tabs.Items[page];
            foreach (var expander in Descendants<Expander>(name.Content as DependencyObject ?? tabs)) expander.IsExpanded = true;
            window.UpdateLayout();
            foreach (var list in Descendants<ItemsControl>(name.Content as DependencyObject ?? tabs))
            {
                foreach (var row in list.Items)
                {
                    Require(row?.ToString()?.Contains(" { ", StringComparison.Ordinal) != true, $"A screen reader would say '{row}'.");
                }
            }

            name.Focus();
            var stops = new List<string>();
            while (stops.Count < 150)
            {
                var at = (UIElement)System.Windows.Input.FocusManager.GetFocusedElement(window);
                at.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
                var next = (FrameworkElement)System.Windows.Input.FocusManager.GetFocusedElement(window);
                if (ReferenceEquals(next, name)) break;
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(next);
                var said = peer?.GetName();
                Require(next is not TabItem, $"Tab on page {page} went on to the page '{said}'.");
                Require(!string.IsNullOrWhiteSpace(said), $"Tab on page {page} stops at a {next.GetType().Name} without a name, after '{stops.LastOrDefault()}'.");
                stops.Add(said!);
            }

            Require(stops.Count is > 1 and < 150, $"Tab on page {page} stops at {stops.Count} things.");
            Require(tabs.SelectedIndex == page, $"Tab on page {page} opened page {tabs.SelectedIndex}.");
        }

        tabs.SelectedIndex = 4;
        Pump(300, () => { });

        // A page arrives, all of it, and nothing is left moving or half visible.
        tabs.SelectedIndex = 1;
        window.UpdateLayout();
        var cards = ((System.Windows.Controls.Panel)((ScrollViewer)((TabItem)tabs.SelectedItem).Content).Content).Children
            .OfType<FrameworkElement>().ToArray();
        var faint = 0;
        Pump(700, () => faint += cards.Count(card => card.Opacity < 0.9));
        Require(faint > 0, "The page appeared without its entrance.");
        var arrived = cards.Select(card => card.TranslatePoint(new Point(), window)).ToArray();
        Motion.Wanted = false;
        Pump(50, () => { });
        Require(cards.All(card => card.Opacity == 1), "A card was left half visible.");
        Require(cards.Select(card => card.TranslatePoint(new Point(), window)).SequenceEqual(arrived), "A card is still arriving.");
        Motion.Wanted = true;

        // The ring, through a whole evening. After being on once, a failure has to show.
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        var ring = (UIElement)window.FindName("ConnectionRingComplete");
        var arc = (UIElement)window.FindName("ConnectionRingArc");
        double Turned() => ((TransformGroup)arc.RenderTransform).Children.OfType<RotateTransform>().Single().Angle;
        viewModel.PreviewConnection(ConnectionPhase.Verifying);
        window.UpdateLayout();
        var before = Turned();
        Pump(200, () => { });
        Require(Turned() != before, "The ring does not turn while it works.");
        Motion.Wanted = false;
        before = Turned();
        Pump(200, () => { });
        Require(Turned() == before, "The ring kept turning after motion was turned off.");
        Require(arc.Opacity == 1, "The working ring vanished with motion off.");
        Motion.Wanted = true;

        var step = 0;
        foreach (var phase in new[] { ConnectionPhase.Ready, ConnectionPhase.Verifying, ConnectionPhase.Connected, ConnectionPhase.Failed })
        {
            viewModel.PreviewConnection(phase);
            var from = Stopwatch.StartNew();
            var next = 0L;
            Pump(900, () =>
            {
                if (phase == ConnectionPhase.Ready || from.ElapsedMilliseconds < next) return;
                next += 100;
                SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"motion-{step++:00}-{phase}");
            });
            var shown = phase is ConnectionPhase.Connected or ConnectionPhase.Failed;
            Require(Math.Abs(ring.Opacity - (shown ? 1 : 0)) < 0.01, $"The ring is {(shown ? "missing" : "still there")} when the connection is {phase}.");
        }

        viewModel.PreviewConnection(ConnectionPhase.Ready);

        // The streaks run with the download and are back in their place after it.
        var update = new AppUpdate(new Version(1, 1, 0, 210), 87_031_808, new string('0', 64), []);
        var streaks = (FrameworkElement)window.FindName("UpdateStreaks");
        double StreaksAt() => streaks.TranslatePoint(new Point(), (UIElement)streaks.Parent).X;
        viewModel.PreviewUpdate(UpdateStage.Available, update);
        window.UpdateLayout();
        var (home, farthest) = (StreaksAt(), double.MinValue);
        viewModel.PreviewUpdate(UpdateStage.Downloading, update, 0.42);
        Pump(300, () => farthest = Math.Max(farthest, StreaksAt()));
        Require(farthest > home + 5, "Nothing moves while an update is downloaded.");
        viewModel.PreviewUpdate(UpdateStage.Ready, update);
        Pump(60, () => { });
        Require(Math.Abs(StreaksAt() - home) < 0.01, "The streaks are still running after the download.");
        viewModel.PreviewUpdate(UpdateStage.None);

        Motion.Wanted = false;
        window.UpdateLayout();
    }

    /// <summary>Lets the window run for a while, looking at it on every frame.</summary>
    private static void Pump(int milliseconds, Action look)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var clock = Stopwatch.StartNew();
        void OnFrame(object? sender, EventArgs e)
        {
            look();
            if (clock.ElapsedMilliseconds >= milliseconds) frame.Continue = false;
        }

        CompositionTarget.Rendering += OnFrame;
        try
        {
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        finally
        {
            CompositionTarget.Rendering -= OnFrame;
        }
    }

    /// <summary>
    /// Waits for the window to go, not for a fixed time: it goes once the thread has nothing
    /// more urgent to do, which on a busy machine can take longer than any short guess.
    /// </summary>
    private static void CloseAndWait(Window window)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var limit = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(5) };
        limit.Tick += (_, _) => frame.Continue = false;
        window.Closed += (_, _) => frame.Continue = false;
        limit.Start();
        window.Close();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        limit.Stop();
    }

    /// <summary>Every shortcut on the main screen opens the page it names.</summary>
    private static void VerifyShortcuts(MainWindow window, TabControl tabs)
    {
        tabs.SelectedIndex = 0;
        window.UpdateLayout();
        var shortcuts = Descendants<Button>(window).Where(b => b is { IsVisible: true, Tag: string }).ToArray();
        Require(shortcuts.Length == 4, $"Expected four shortcuts on the main screen, found {shortcuts.Length}.");

        foreach (var shortcut in shortcuts)
        {
            tabs.SelectedIndex = 0;
            shortcut.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var page = ((string)shortcut.Tag).Split(':')[0];
            Require(tabs.SelectedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) == page,
                $"A shortcut to page {page} opened page {tabs.SelectedIndex}.");
        }
    }

    /// <summary>Puts an element at the end of its entrance.</summary>
    private static void Settle(UIElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.SetCurrentValue(UIElement.OpacityProperty, 1d);
    }

    private static void SaveWhole(FrameworkElement content, string name)
    {
        var size = new Size(content.ActualWidth + 40, content.ActualHeight + 40);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle((Brush)Application.Current.Resources["AppWindowBackgroundBrush"], null, new Rect(size));
            context.DrawRectangle(
                new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null,
                new Rect(20, 20, content.ActualWidth, content.ActualHeight));
        }

        SaveVisual(drawing, size, name);
    }

    private static void SaveFrame(MainWindow window, string scenario)
    {
        SaveVisual(window, new Size(window.ActualWidth, window.ActualHeight), $"latency-{scenario}");
    }

    private static void SaveVisual(Visual visual, Size size, string name)
    {
        var directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "ui-selftest"));
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width),
            (int)Math.Ceiling(size.Height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, $"{name}.png"));
        encoder.Save(output);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
