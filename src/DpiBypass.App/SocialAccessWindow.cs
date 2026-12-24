using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DpiBypass.App.Infrastructure;
using DpiBypass.Core;
using DpiBypass.Core.SocialAccess;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Panel = System.Windows.Controls.Panel;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextBox = System.Windows.Controls.TextBox;

namespace DpiBypass.App;

/// <summary>One form and one coordinator for both modes; the link stays in this window.</summary>
public sealed class SocialAccessWindow : Window
{
    private readonly IProtectionController _service;
    private readonly WindowsSocialRuntime _runtime;
    private readonly CheckBox _enabled = Switch("Deneyleri aç", "Açık olsa da sen \"Başlat\" demeden hiçbir şey denenmez.");
    private readonly ComboBox _platform = List("Hangi uygulama?", "YouTube", "Instagram");
    private readonly ComboBox _problem = List("Sorun ne?", "Site ya da uygulama açılmıyor", "Yaş ya da kimlik doğrulaması isteniyor",
        "Bot doğrulaması isteniyor", "İçerik açılıyor ama video oynamıyor", "Çok yavaş", "Emin değilim");
    private readonly TextBox _url = new() { MaxLength = 2048, MinHeight = 34, Padding = new Thickness(10, 7, 10, 7) };
    private readonly ComboBox _operation = List("Ne yapmak istiyorsun?", "Bu içeriği açmak", "Videoyu oynatmak", "Hesabımın akışını görmek");
    private readonly ComboBox _goal = List("Nasıl giriyorsun?", "Kendi hesabımla", "Hesapsız, herkese açık içeriğe");
    private readonly ComboBox _surface = List("Nerede açmaya çalışıyorsun?", "Kendi uygulamasında", "Tarayıcıda");
    private readonly ComboBox _baseline = List("Sorun şu anda da var mı?", "Evet, var", "Hayır, şu anda açılıyor", "Bilmiyorum");
    private readonly ComboBox _mode = List("Sonucu kim kontrol etsin?", "Ben bakıp söyleyeceğim", "Uygulama kendisi baksın (Beta)");
    private readonly CheckBox _network = Switch("Aşma yöntemini değiştirmeyi dene",
        "Deneme sürerken korunan diğer siteler de o yöntemi kullanır. Koruma açık olmalı.");
    private readonly CheckBox _allowWeb = Switch("Aynı içeriği tarayıcıda açmayı dene", "Yalnızca YouTube'un ve Instagram'ın kendi sitesi açılır.");
    private readonly CheckBox _data = Switch("Uygulamanın test sekmesini kullanmasına izin ver",
        "İçerik yeniden yüklendiği için internet kotandan harcar. Bu izin pencere kapanınca biter.");
    private readonly TextBlock _companion = Text("CaptionStyle",
        "Bunun için tarayıcıya ayrı bir eklenti kurulmalı: uygulama klasöründeki browser-companion. Şimdilik yalnızca YouTube videolarında çalışır.");
    private readonly TextBlock _status = Text("BodyStyle");
    private readonly TextBlock _detail = Text("CaptionStyle");
    private readonly StackPanel _form = new();
    private readonly List<(Button Button, Func<ExperimentState, bool> Fits)> _actions = [];

    // What this window itself has to say, until the experiment has something newer.
    private (string Text, long Version)? _note;
    private bool _partial;
    private bool _previewing;
    private bool _busy;
    private bool _closing;

    public SocialAccessWindow(IProtectionController service)
    {
        _service = service;
        _runtime = service.SocialExperiments;
        Title = "Sosyal Erişim Deneyleri";
        Width = 680;
        MinWidth = 480;
        MinHeight = 420;
        // A laptop at 125% has room for less than the whole form, and a centred window
        // taller than the screen has its title bar above the top of it.
        Height = Math.Min(850, SystemParameters.WorkArea.Height - 40);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true;
        SetResourceReference(FontFamilyProperty, "Type.Family");
        SetResourceReference(BackgroundProperty, "AppWindowBackgroundBrush");
        SourceInitialized += (_, _) => WindowBackdrop.UpdateTitleBarTheme(this, ThemeManager.IsSystemDark());

        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 24) };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        body.Children.Add(Text("PageTitleStyle", "Sosyal Erişim Deneyleri (Alpha)"));
        body.Children.Add(Text("CaptionStyle",
            "YouTube ya da Instagram'da bir içerik açılmıyorsa yöntemleri sırayla dener. Açılıp açılmadığını her seferinde sen söylersin. "
            + "Henüz deneme aşamasında, işe yaramayabilir."));
        Card(body, _enabled);

        Card(_form, Text("SectionTitleStyle", "Açılmayan içerik"),
            Field(_platform), Field(_problem), Field(_url, "İçeriğin bağlantısı", "Videoda ya da gönderide \"Paylaş\"a basıp bağlantıyı kopyala."),
            Field(_operation), Field(_goal), Field(_surface), Field(_baseline));
        Card(_form, Text("SectionTitleStyle", "Neler denensin"), _network, _allowWeb, Field(_mode), _companion, _data);
        body.Children.Add(_form);

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Card(body, Text("SectionTitleStyle", "Sonuç"), _status, buttons);
        var runtime = _runtime.Coordinator;

        Action(buttons, "Başlat", StartAsync, CanStart, primary: true);
        Action(buttons, "Evet, açıldı", () => runtime.FeedbackAsync(runtime.CreateFeedback(UserOutcome.RESOLVED)),
            state => state.Phase is ExperimentPhase.WAITING_FOR_USER or ExperimentPhase.PROBING or ExperimentPhase.AUTO_EVALUATING || NeedsATouch(state), primary: true);
        Action(buttons, "Hayır, sıradakini dene", () => runtime.FeedbackAsync(runtime.CreateFeedback(UserOutcome.STILL_PRESENT)), Asks);
        Action(buttons, "Bir kısmı çalışıyor", async () =>
        {
            await runtime.FeedbackAsync(runtime.CreateFeedback(UserOutcome.PARTIAL));
            _partial = Asks(runtime.State);
        }, state => Asks(state) && !_partial);
        Action(buttons, "Böyle kalsın", () => runtime.AcceptPartialAsync(), state => Asks(state) && _partial);
        Action(buttons, "Şu an bakamıyorum", () => runtime.FeedbackAsync(runtime.CreateFeedback(UserOutcome.NOT_TESTED)), Asks);
        Action(buttons, "Oynattım, devam et", () => runtime.ResumeObservationAsync(), NeedsATouch);
        Action(buttons, "Kendim kontrol edeceğim", () => runtime.ContinueManuallyAsync(), state => NeedsATouch(state)
            || !runtime.HasResources && (state.FinishReason is FinishReason.AUTO_INCONCLUSIVE or FinishReason.AUTO_UNAVAILABLE
                || state.PauseReason == "USER_UNABLE_TO_TEST"));
        Action(buttons, "Bende hâlâ açılmıyor", () => runtime.CorrectAutoPassAsync(), state => state.FinishReason == FinishReason.RESOLVED_AUTO_OBSERVED);
        Action(buttons, "Kalanları dene", () => runtime.ResumeRemainingAsync(), state => state.PauseReason == "BUDGET_LIMIT" && !runtime.HasResources);
        Action(buttons, "Durdur ve geri al", () => runtime.StopAsync(), state => runtime.HasResources || IsWorking(state));

        var records = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Action(records, "Özeti kaydet", ExportAsync, _ => runtime.Results.Count > 0);
        Action(records, "Geçmişi sil", () => { _runtime.History.Clear(); Say("Deneme geçmişi silindi."); return Task.CompletedTask; }, _ => true);
        var details = new Expander { Header = "Ayrıntılar", Content = Stack(_detail, records), Margin = new Thickness(0, 12, 0, 0) };
        details.SetResourceReference(StyleProperty, "AdvancedExpanderStyle");
        body.Children.Add(details);

        _enabled.IsChecked = service.Settings.SocialAccess.Enabled;
        _mode.SelectedIndex = service.Settings.SocialAccess.TestMode == "AUTO_BETA" ? 1 : 0;
        _network.IsChecked = service.Settings.SocialAccess.AllowNetworkChanges;
        _data.IsChecked = false; // one-session data preference is never replayed on startup

        // Not Click: a screen reader switches it without one.
        _enabled.Checked += async (_, _) => await SwitchAsync();
        _enabled.Unchecked += async (_, _) => await SwitchAsync();
        _mode.SelectionChanged += async (_, _) =>
        {
            service.Settings.SocialAccess.TestMode = _mode.SelectedIndex == 1 ? "AUTO_BETA" : "MANUAL";
            service.SaveSettings();
            if (runtime.Context is null) Refresh();
            else await RunAsync(() => runtime.SwitchModeAsync(_mode.SelectedIndex == 1 ? TestMode.AUTO_BETA : TestMode.MANUAL));
        };
        _problem.SelectionChanged += (_, _) => { if (_problem.SelectedIndex == 3) _operation.SelectedIndex = 1; };
        runtime.Changed += OnChanged;
        Loaded += async (_, _) =>
        {
            if (_enabled.IsChecked == true) await RunAsync(() => _runtime.EnableAsync(true));
            Refresh();
        };
        Closing += async (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true;
            // What could not be put back is said once; asked to close again, the window goes.
            var said = runtime.State.Phase == ExperimentPhase.RECOVERY_REQUIRED;
            await RunAsync(() => runtime.StopAsync());
            // With nothing to stop that takes no time at all, and a window that is still
            // answering "may I close?" cannot be closed.
            await System.Windows.Threading.Dispatcher.Yield();
            if (_closing || (runtime.State.Phase == ExperimentPhase.RECOVERY_REQUIRED && !said)) return;
            runtime.Changed -= OnChanged;
            _closing = true;
            Close();
        };
        Refresh();
    }

    private Task SwitchAsync() => _previewing
        ? Task.CompletedTask
        : RunAsync(async () =>
        {
            await _runtime.EnableAsync(_enabled.IsChecked == true);
            _service.SaveSettings();
        });

    /// <summary>The form as it looks switched on, without switching anything on.</summary>
    internal void Preview(bool on)
    {
        _previewing = true;
        _enabled.IsChecked = on;
        _previewing = false;
        Refresh();
    }

    private bool CanStart(ExperimentState state) => !_runtime.Coordinator.HasResources && !IsWorking(state);

    private static bool Asks(ExperimentState state) => state.Phase == ExperimentPhase.WAITING_FOR_USER;

    private static bool NeedsATouch(ExperimentState state) => state is { Phase: ExperimentPhase.PAUSED, PauseReason: "USER_ACTION_REQUIRED" };

    private static bool IsWorking(ExperimentState state) => state.Phase
        is not (ExperimentPhase.IDLE or ExperimentPhase.DISABLED or ExperimentPhase.FINISHED or ExperimentPhase.PAUSED);

    private async Task StartAsync()
    {
        var platform = _platform.SelectedIndex == 0 ? "youtube" : "instagram";
        if (SocialTarget.FromInput(platform, _url.Text) is not { } target)
        {
            Say(platform == "youtube"
                ? "Bir YouTube videosunun bağlantısını yapıştır. Örneğin: https://youtu.be/…"
                : "Bir Instagram gönderisinin ya da Reels videosunun bağlantısını yapıştır. Örneğin: https://www.instagram.com/p/…");
            _url.Focus();
            return;
        }

        var original = _surface.SelectedIndex == 0 ? "OFFICIAL_NATIVE_APP" : "OFFICIAL_WEB";
        var problem = _problem.SelectedIndex switch
        {
            0 => ProblemClass.NETWORK_UNREACHABLE,
            1 => ProblemClass.AGE_OR_ID_VERIFICATION_REQUIRED,
            2 => ProblemClass.BOT_CHALLENGE,
            3 => ProblemClass.MEDIA_PATH_FAILURE,
            4 => ProblemClass.POSSIBLE_THROTTLING,
            _ => ProblemClass.UNKNOWN,
        };
        var goal = new SocialGoal
        {
            PlatformId = platform,
            ProblemClass = problem,
            OriginalSurface = original,
            IdentityContext = _goal.SelectedIndex == 0 ? "SAME_ACCOUNT" : "ANONYMOUS",
            AllowedSurfaces = _allowWeb.IsChecked == true ? new[] { original, "OFFICIAL_WEB" }.Distinct().ToArray() : [original],
            PublicFallbackAllowed = _goal.SelectedIndex == 1,
            RequiredCapabilities =
            [
                problem == ProblemClass.MEDIA_PATH_FAILURE ? "PLAY_MEDIA" : _operation.SelectedIndex switch
                {
                    1 => "PLAY_MEDIA",
                    2 => "VIEW_ACCOUNT_FEED",
                    _ => "VIEW_SELECTED_CONTENT",
                },
            ],
        };
        _service.Settings.SocialAccess.AllowNetworkChanges = _network.IsChecked == true;
        _service.Settings.SocialAccess.AllowMeteredRenderer = _data.IsChecked == true;
        _service.SaveSettings();
        await _runtime.Coordinator.StartAsync(goal, target, _mode.SelectedIndex == 1 ? TestMode.AUTO_BETA : TestMode.MANUAL,
            _baseline.SelectedIndex switch { 0 => true, 1 => false, _ => (bool?)null });
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Refresh);

    private void Say(string text) => _note = (text, _runtime.Coordinator.State.Version);

    private void Refresh()
    {
        var coordinator = _runtime.Coordinator;
        var state = coordinator.State;
        var on = _enabled.IsChecked == true;
        if (_note is { } note && note.Version != state.Version) _note = null;
        if (!Asks(state)) _partial = false;

        _status.Text = _note?.Text ?? SocialMessages.Describe(state, coordinator.EligibilityResults, on);
        _form.IsEnabled = on && !IsWorking(state) && !coordinator.HasResources;
        _form.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _companion.Visibility = _data.Visibility = _mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (button, fits) in _actions)
        {
            button.Visibility = (on || button.Content is "Geçmişi sil" || coordinator.HasResources) && fits(state) ? Visibility.Visible : Visibility.Collapsed;
            // A running trial can always be stopped; everything else waits its turn.
            button.IsEnabled = !_busy || button.Content is "Durdur ve geri al" or "Evet, açıldı";
        }

        var result = coordinator.Results.LastOrDefault();
        _detail.Text = $"Bağlantı: {_runtime.LastNetworkProbe?.Path ?? "ölçülmedi"} · {_runtime.LastNetworkProbe?.Outcome ?? "sonuç yok"}\n"
            + $"Son deneme: {result?.CandidateId ?? "yok"} · {result?.AutoVerdict.ToString() ?? "ölçülmedi"} · {result?.ReasonCode ?? "neden yok"}\n"
            + $"Bu tur: {coordinator.Budget.Attempts}/12 yöntem · {coordinator.Budget.Requests}/24 istek · {coordinator.Budget.Bytes / 1024}/5120 KB";
    }

    private Task ExportAsync()
    {
        var dialog = new SaveFileDialog { Filter = "JSON dosyası|*.json", FileName = "sosyal-erisim-ozeti.json" };
        if (dialog.ShowDialog(this) == true)
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_runtime.Coordinator.Results, SocialJson.Options));
            Say("Özet kaydedildi. İçinde bağlantı ya da hesap bilgisi yok.");
        }

        return Task.CompletedTask;
    }

    private async Task RunAsync(Func<Task> action)
    {
        _note = null;
        _busy = true;
        Refresh();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Say(UserMessages.For(ex));
        }
        finally
        {
            _busy = false;
            Refresh();
        }
    }

    private void Action(Panel parent, string label, Func<Task> action, Func<ExperimentState, bool> fits, bool primary = false)
    {
        var button = new Button { Content = label, MinWidth = 120, Margin = new Thickness(0, 0, 8, 8) };
        button.SetResourceReference(StyleProperty, primary ? "PrimaryActionButtonStyle" : "SecondaryActionButtonStyle");
        button.Click += async (_, _) => await RunAsync(action);
        parent.Children.Add(button);
        _actions.Add((button, fits));
    }

    private static CheckBox Switch(string label, string description)
    {
        var box = new CheckBox { Content = label, BorderThickness = new Thickness(0) };
        ActionButton.SetDescription(box, description);
        AutomationProperties.SetHelpText(box, description);
        box.SetResourceReference(StyleProperty, "SettingSwitchStyle");
        return box;
    }

    private static ComboBox List(string label, params string[] items)
    {
        var box = new ComboBox { ItemsSource = items, SelectedIndex = 0, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, label);
        NestedScrolling.SetIgnoreWheel(box, true);
        return box;
    }

    private static TextBlock Text(string style, string text = "")
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    private static StackPanel Field(FrameworkElement control, string? label = null, string? hint = null)
    {
        label ??= AutomationProperties.GetName(control);
        AutomationProperties.SetName(control, label);
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        var name = Text("FieldLabelStyle", label);
        name.Margin = new Thickness(0, 12, 0, 4);
        var field = Stack(name, control);
        if (hint is not null) field.Children.Add(Text("HintStyle", hint));
        return field;
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var stack = new StackPanel();
        foreach (var child in children) stack.Children.Add(child);
        return stack;
    }

    private static void Card(Panel parent, params UIElement[] children)
    {
        var card = new Border { Child = Stack(children), Margin = new Thickness(0, 12, 0, 0) };
        card.SetResourceReference(StyleProperty, "CardStyle");
        parent.Children.Add(card);
    }
}
