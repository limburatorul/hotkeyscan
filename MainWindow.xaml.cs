using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace HotkeyScan;

public record Verdict(string Label, string Text, Brush Paint);
public record Row(string Hotkey, string Owner, bool Unknown);
public record AppRow(string Name, string Mechanism, string Defaults, Brush Paint);

/// The one place colours are decided, shared by both windows.
internal static class Paints
{
    public static readonly Brush Good = Frozen(0x18, 0x7A, 0x3E);
    public static readonly Brush Warn = Frozen(0xB0, 0x5A, 0x0B);
    public static readonly Brush Bad = Frozen(0xC0, 0x3A, 0x2B);
    public static readonly Brush Dim = Frozen(0x71, 0x76, 0x7E);
    public static readonly Brush Ink = Frozen(0x1B, 0x1D, 0x21);
    public static readonly Brush Lit = Frozen(0x2C, 0x5F, 0xE0);
    public static readonly Brush Idle = Frozen(0xEE, 0xF0, 0xF3);
    public static readonly Brush White = Frozen(0xFF, 0xFF, 0xFF);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<Verdict> verdicts = new();
    private readonly ObservableCollection<Row> shown = new();
    private readonly List<Row> all = new();

    private List<Declared> declared = new();
    private List<KnownApp> apps = new();
    private Combo? current;

    /// Set instead of current for a double-tap binding ("double-tap Win"): only Press it can test those.
    private uint tapVk;

    /// Set while the empirical test injects keys, so the capture box ignores its own keystrokes.
    private bool injecting;

    public MainWindow()
    {
        InitializeComponent();
        Dialog.PaintCaption(this);
        VerdictList.ItemsSource = verdicts;
        Results.ItemsSource = shown;
        Loaded += Load;
        // before the card is rewritten: it holds the version that ran last
        bool updated = WhatsNewWindow.DueAfterUpdate(Ecosystem.PreviousVersion());
        Task.Run(Ecosystem.WriteCard);
        if (updated) Loaded += (_, _) => WhatsNewWindow.Open(this);
        Loaded += async (_, _) => await CheckForUpdate();
        // the app may stay open for days: a release published meanwhile is fetched within the hour
        var again = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        again.Tick += async (_, _) => await CheckForUpdate();
        again.Start();
        nudge.Tick += (_, _) => Nudge();
        IsVisibleChanged += (_, _) => ArmNudge();
        StateChanged += (_, _) => ArmNudge();
    }

    // ---------- Buy me a pizza ----------

    /// 3 s after the window first shows, then every 10 s while it is on screen.
    private readonly System.Windows.Threading.DispatcherTimer nudge = new() { Interval = TimeSpan.FromSeconds(3) };

    /// Stopped while minimized or hidden, and never started with Windows' animation effects off.
    private void ArmNudge()
    {
        if (IsVisible && WindowState != WindowState.Minimized && SystemParameters.ClientAreaAnimation) nudge.Start();
        else nudge.Stop();
    }

    /// A 700 ms double pulse around the centre (1, 1.06, 1, 1.03, 1), brightening at the peaks.
    private void Nudge()
    {
        nudge.Interval = TimeSpan.FromSeconds(10);
        if (PizzaButton.IsMouseOver) return;
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var scale = new DoubleAnimationUsingKeyFrames();
        var paint = new ColorAnimationUsingKeyFrames();
        foreach (var (ms, size, peak) in new[] { (140, 1.06, true), (300, 1.0, false), (420, 1.03, true), (700, 1.0, false) })
        {
            var at = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms));
            scale.KeyFrames.Add(new EasingDoubleKeyFrame(size, at, ease));
            paint.KeyFrames.Add(new EasingColorKeyFrame(peak ? Color.FromRgb(0xF2, 0x55, 0x55) : Color.FromRgb(0xD6, 0x3A, 0x3A), at, ease));
        }
        var grow = (ScaleTransform)PizzaButton.RenderTransform;
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        PizzaButton.Background.BeginAnimation(SolidColorBrush.ColorProperty, paint);
    }

    private void Pizza_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://buymeacoffee.com/protagonistlabs") { UseShellExecute = true });

    private readonly Offered offered = new();

    private async Task CheckForUpdate()
    {
        if (await Updater.UpdateInPlace() is { } version && offered.Found(version)) ShowUpdate();
    }

    /// The bar at the bottom edge, or the one line it folds into after Later.
    private void ShowUpdate()
    {
        UpdateText.Text = $"Version {offered.Version} is ready";
        UpdateNotes.Text = Updater.Notes;
        UpdateNotes.Visibility = Updater.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLinkText.Text = $"Install version {offered.Version}";
        UpdateButtons.Visibility = Visibility.Visible;
        UpdateBar.Visibility = offered.Folded ? Visibility.Collapsed : Visibility.Visible;
        UpdateLine.Visibility = offered.Folded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateInstall_Click(object sender, RoutedEventArgs e) => Install();

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        offered.Later();
        ShowUpdate();
    }

    private void Install()
    {
        if (Updater.Restart()) { Application.Current.Shutdown(); return; }
        // the file was changed on the disk: not run, said in the bar and fetched again
        UpdateText.Text = "Update not installed";
        UpdateNotes.Text = "The downloaded file could not be used. HotkeyScan is fetching it again.";
        UpdateNotes.Visibility = Visibility.Visible;
        UpdateButtons.Visibility = Visibility.Collapsed;
        UpdateBar.Visibility = Visibility.Visible;
        UpdateLine.Visibility = Visibility.Collapsed;
        offered.Forget();
        _ = CheckForUpdate();
    }

    private void ShowOffer() => OfferLine.Visibility = Visibility.Visible;

    private async void Load(object sender, RoutedEventArgs e)
    {
        Status.Text = "reading the configs of running apps…";
        var found = await Task.Run(() => (Apps: AppScan.RunningKnownApps(), Declared: AppScan.DeclaredHotkeys()));

        apps = found.Apps;
        declared = found.Declared;
        AppsList.ItemsSource = apps.Select(a => new AppRow(
            a.Name,
            a.Mechanism switch
            {
                "hook" => "keyboard hook - invisible to the probe",
                "system" => "built into Windows",
                _ => "reserves them in the kernel - the probe sees these",
            },
            a.Defaults,
            a.Mechanism == "hook" ? Paints.Warn : Paints.Dim));

        Status.Text = $"{apps.Count} known apps running, {declared.Count} hotkeys read out of their configs.";
        // two of our apps on one combination is a fact HotkeyScan already knows, so it says so without being asked
        foreach (var clash in AppScan.Clashes(declared).Values) Status.Text += $" {clash}.";
        HotkeyBox.Focus();

        // HotkeyScan --check "Alt+Space": a sister app couldn't register that combination, so the
        // question is who holds it - check at once and point at Find the owner.
        var args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, "--check");
        if (at > 0 && at + 1 < args.Length)
        {
            HotkeyBox.Text = args[at + 1].Trim();
            if (current is Combo combo)
            {
                Check_Click(this, e);
                FindButton.Style = (Style)FindResource("Primary");
                CheckButton.ClearValue(StyleProperty);
                FindButton.Focus();
                Status.Text = $"Another app couldn't register {combo}. Find the owner names the program holding it.";
            }
        }

        var (cards, installed) = await Task.Run(() =>
        {
            var sisters = Ecosystem.Sisters.Concat(Ecosystem.Paid).DistinctBy(s => s.Id).ToList();
            var found = sisters.Select(s => (s.Id, Card: Ecosystem.ReadCard(s.Id))).Where(c => c.Card != null).ToDictionary(c => c.Id, c => c.Card!);
            // the card first; one that hasn't run since it was installed has none yet, only its Uninstall entry
            return (found, sisters.Where(s => found.ContainsKey(s.Id) || Ecosystem.HasUninstallEntry(s.Name)).Select(s => s.Id).ToHashSet());
        });
        ShowWorksWith(cards, installed);
    }

    private void WhatsNew_Click(object sender, RoutedEventArgs e) => WhatsNewWindow.Open(this);

    /// The sisters that send their taken hotkeys here, and, for someone who bought one of our paid apps,
    /// one quiet line with 30% off the paid ones not installed.
    private void ShowWorksWith(Dictionary<string, Ecosystem.Card> cards, HashSet<string> installed)
    {
        Inline Link(string name, string url)
        {
            var link = new Hyperlink(new Run(name)) { NavigateUri = new Uri(url) };
            link.RequestNavigate += Link_Navigate;
            return link;
        }

        var lines = new List<List<Inline>>();
        foreach (var (id, name) in Ecosystem.Sisters.Where(s => installed.Contains(s.Id)))
            lines.Add(new() { new Run(name), new Run(" · sends a hotkey it can't register here, and its own are checked against our other apps") });
        foreach (var (id, name) in Ecosystem.Sisters.Where(s => !installed.Contains(s.Id)).Take(3))
            lines.Add(new() { Link(name, Ecosystem.Page(id, null)), new Run(" · would send a hotkey it can't register here") });

        if (cards.Values.Any(c => c.Paid && c.Edition == "full"))
        {
            var offers = Ecosystem.Paid.Where(p => !installed.Contains(p.Id)).Take(4).ToList();
            if (offers.Count > 0)
            {
                var line = new List<Inline> { new Run("Owners of one of our apps get 30% off the others: ") };
                for (int i = 0; i < offers.Count; i++)
                {
                    if (i > 0) line.Add(new Run(" · "));
                    line.Add(Link(offers[i].Name, Ecosystem.Page(offers[i].Id, offers[i].Id == "shelf" ? "SECOND30SHELF" : "SECOND30")));
                }
                lines.Add(line);
            }
        }

        WorksText.Inlines.Clear();
        foreach (var line in lines)
        {
            if (WorksText.Inlines.Count > 0) WorksText.Inlines.Add(new LineBreak());
            WorksText.Inlines.AddRange(line);
        }
    }

    // ---------- the combination ----------

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (injecting) { e.Handled = true; return; }

        var mods = KeyMods.None;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= KeyMods.Ctrl;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= KeyMods.Alt;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= KeyMods.Shift;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)) mods |= KeyMods.Win;

        // With no Ctrl, Alt or Win held the box stays an ordinary text field, so a combination
        // Windows eats before we ever see it can still be typed by hand.
        if ((mods & (KeyMods.Ctrl | KeyMods.Alt | KeyMods.Win)) == 0) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        e.Handled = true;
        HotkeyBox.Text = new Combo(mods, vk).ToString();
        HotkeyBox.CaretIndex = HotkeyBox.Text.Length;
    }

    private void HotkeyBox_TextChanged(object sender, RoutedEventArgs e)
    {
        current = Keys.TryParse(HotkeyBox.Text, out var combo) ? combo : null;
        var tap = Regex.Match(HotkeyBox.Text.Trim(), @"^double-tap (win|ctrl|alt|shift)$", RegexOptions.IgnoreCase);
        tapVk = !tap.Success ? 0 : tap.Groups[1].Value.ToLowerInvariant() switch { "win" => 0x5Bu, "ctrl" => 0x11u, "alt" => 0x12u, _ => 0x10u };
        CheckButton.IsEnabled = FindButton.IsEnabled = current != null;
        PressButton.IsEnabled = current != null || tapVk != 0;

        // A verdict belongs to the combination it was made for.
        verdicts.Clear();
        VerdictCard.Visibility = TellButton.Visibility = Visibility.Collapsed;
    }

    // ---------- verdict ----------

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (current is not Combo combo) return;
        ShowOffer();

        verdicts.Clear();
        VerdictCard.Visibility = Visibility.Visible;
        TellButton.Visibility = Visibility.Collapsed;

        var probe = Win32.TryClaim(combo, out int error);
        verdicts.Add(probe switch
        {
            Probe.Free => new Verdict("kernel probe", "free - nothing holds it through RegisterHotKey", Paints.Good),
            Probe.Taken => new Verdict("kernel probe", "TAKEN - another process has reserved it", Paints.Warn),
            _ => new Verdict("kernel probe", $"could not be tested (error {error})", Paints.Bad),
        });

        verdicts.Add(Reserved.TryGet(combo, out var what)
            ? new Verdict("Windows", "system shortcut: " + what, Paints.Warn)
            : new Verdict("Windows", "not a system shortcut", Paints.Dim));

        var matches = declared.Where(d => d.Combo == combo).ToList();
        bool clash = AppScan.Clashes(matches).TryGetValue(combo, out var clashText);
        if (clash) verdicts.Add(new Verdict("our apps", clashText!, Paints.Bad));
        if (matches.Count == 0)
            verdicts.Add(new Verdict("app configs", "no match in PowerToys, ShareX, OBS, AutoHotkey, Raycast or our apps' cards", Paints.Dim));
        else
            foreach (var d in matches.Where(d => !(clash && d.Source == AppScan.CardSource)))
                verdicts.Add(new Verdict("app configs", $"{d.App} - {d.What}"
                    + (Held(d, probe == Probe.Taken) is { } held ? $" ({held})" : "") + $"\n{d.Source}", Paints.Warn));

        if (probe == Probe.Taken && !Reserved.TryGet(combo, out _) && matches.Count == 0)
        {
            verdicts.Add(new Verdict("owner", "unknown - \"Find the owner\" can name the program that reserved it", Paints.Warn));
            TellButton.Visibility = Visibility.Visible;
        }

        var hooks = apps.Where(a => a.Mechanism == "hook").Select(a => a.Name).ToList();
        if (hooks.Count > 0)
            verdicts.Add(new Verdict("hook suspects",
                string.Join(", ", hooks) + " - they take keys without reserving them, so only \"Press it\" can catch them", Paints.Dim));
    }

    /// Our apps' cards say whether they hold their combination, but that is only a declaration: one that
    /// crashed leaves "registered": true behind. The probe is the live answer, so the two are read together.
    private static string? Held(Declared d, bool taken) => (d.Registered, taken) switch
    {
        (true, false) => "its card says it holds it, but nothing does now: it isn't running, or it stopped without updating its card",
        (false, true) => "it could not register it: something else holds it",
        (false, false) => "it could not register it; nothing holds it now, so restarting it should",
        (null, false) => "not held right now",
        _ => null,
    };

    /// The only way to catch a keyboard hook: press the combination and watch what moves.
    private async void Press_Click(object sender, RoutedEventArgs e)
    {
        string what;
        if (current is Combo c) what = c.ToString();
        else if (tapVk != 0) what = HotkeyBox.Text.Trim();
        else return;

        if (!Dialog.Show(this, "Empirical test",
            $"This presses {what} for real - whatever owns it will actually fire.\n\nContinue?", "Press it")) return;

        PressButton.IsEnabled = false;
        Status.Text = $"pressing {what}…";

        int self = Environment.ProcessId;
        var before = Win32.Foreground();
        IntPtr focusBefore = Win32.FocusedWindow();
        var windowsBefore = Win32.VisibleWindows();
        var processesBefore = Process.GetProcesses().Select(p => p.Id).ToHashSet();
        uint clipboardBefore = Win32.ClipboardSequence();

        injecting = true;
        if (current is Combo combo) Win32.Press(combo);
        else
        {
            Win32.Press(new Combo(KeyMods.None, tapVk));
            await Task.Delay(120);
            Win32.Press(new Combo(KeyMods.None, tapVk));
        }

        // About 1.5 s: long enough for a launcher to draw itself, short enough to still be its doing.
        Win32.WindowInfo? moved = null;
        IntPtr focused = IntPtr.Zero;
        for (int i = 0; i < 10 && moved == null; i++)
        {
            await Task.Delay(150);
            var now = Win32.Foreground();
            if (now != null && now.Handle != before?.Handle) moved = now;
            IntPtr f = Win32.FocusedWindow();
            if (f != IntPtr.Zero && f != focusBefore) focused = f;
        }
        injecting = false;

        foreach (var stale in verdicts.Where(v => v.Label == "pressed it").ToList())
            verdicts.Remove(stale);

        VerdictCard.Visibility = Visibility.Visible;
        var seen = new HashSet<string>();
        void Report(string how, Win32.WindowInfo w)
        {
            if (w.Pid == self) return;
            string line = $"{how} {w.Process} - {Win32.ExePath(w.Pid)}" + (w.Title.Length > 0 ? $"\n\"{w.Title}\"" : "");
            if (seen.Add(line)) verdicts.Add(new Verdict("pressed it", line, Paints.Good));
        }

        if (moved != null) Report("the foreground moved to", moved);
        foreach (var (handle, info) in Win32.VisibleWindows())
            if (!windowsBefore.ContainsKey(handle)) Report("a new window from", info);
        if (moved == null && focused != IntPtr.Zero) Report("focus went to", Win32.Describe(focused));
        bool anything = seen.Count > 0;

        foreach (var p in Process.GetProcesses())
        {
            if (processesBefore.Contains(p.Id)) continue;
            verdicts.Add(new Verdict("pressed it", $"new process: {p.ProcessName} - {Win32.ExePath((uint)p.Id)}", Paints.Good));
            anything = true;
        }

        if (Win32.ClipboardSequence() != clipboardBefore)
        {
            verdicts.Add(new Verdict("pressed it", "the clipboard changed - a capture or clipboard tool answered", Paints.Good));
            anything = true;
        }

        if (anything) TellButton.Visibility = Visibility.Collapsed;
        else
        {
            verdicts.Add(new Verdict("pressed it",
                "nothing reacted: held by a keyboard hook or nothing; owner unknown. A hook can also act silently (a mute, a macro, an overlay inside a game).", Paints.Warn));
            TellButton.Visibility = Visibility.Visible;
        }

        PressButton.IsEnabled = true;
        Status.Text = "";
    }

    /// Names whoever registered the combination, by catching the WM_HOTKEY Windows posts to it.
    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        if (current is not Combo combo) return;
        const int seconds = 10;

        if (!Dialog.Show(this, "Find the owner",
            $"To see who receives {combo}, HotkeyScan briefly loads a small hook DLL into running programs "
            + $"for up to {seconds} seconds, then removes it. Nothing leaves this PC.\n\n"
            + "Games with anti-cheat may object to that - close games first.\n\n"
            + $"After you click Start, press {combo} yourself.", "Start")) return;

        foreach (var stale in verdicts.Where(v => v.Label == "owner").ToList())
            verdicts.Remove(stale);
        VerdictCard.Visibility = Visibility.Visible;
        FindButton.IsEnabled = PressButton.IsEnabled = CheckButton.IsEnabled = false;
        injecting = true;   // the capture box must not rewrite itself while the user presses
        Status.Text = $"Press {combo} now - {seconds} s";

        try
        {
            var hit = await OwnerFinder.Find(combo, seconds);
            if (hit != null)
            {
                verdicts.Add(new Verdict("owner", $"{hit.Process} (pid {hit.Pid}) - {hit.Path}"
                    + (hit.Title.Length > 0 ? $"\n\"{hit.Title}\"" : ""), Paints.Good));
                TellButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
                verdicts.Add(new Verdict("owner",
                    $"nothing caught in {seconds} s. It wasn't pressed, nothing reserved it (a keyboard hook - try Press it), "
                    + (admin ? "or the owner never reads its message queue."
                             : "or the owner runs as administrator: those are only reachable when HotkeyScan runs as administrator too."),
                    Paints.Warn));
                TellButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            verdicts.Add(new Verdict("owner", "could not run: " + ex.Message, Paints.Bad));
        }
        finally
        {
            injecting = false;
            FindButton.IsEnabled = PressButton.IsEnabled = CheckButton.IsEnabled = true;
            Status.Text = "";
        }
    }

    /// Shows the whole report first so the user can cut lines; the mail client sends it, never HotkeyScan.
    private void Tell_Click(object sender, RoutedEventArgs e)
    {
        var names = Process.GetProcesses().Select(p => p.ProcessName)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        string body = $"Combination: {HotkeyBox.Text.Trim()}\n"
            + $"HotkeyScan: {typeof(App).Assembly.GetName().Version?.ToString(3)}\n"
            + $"Windows build: {Environment.OSVersion.Version}\n"
            + "What HotkeyScan said:\n" + string.Join("\n", verdicts.Select(v => $"  {v.Label}: {v.Text.Replace("\n", " ")}")) + "\n"
            + "Running processes (delete any you'd rather not share):\n" + string.Join("\n", names);

        var text = new TextBox
        {
            Text = body, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"), FontSize = 12,
        };
        AutomationProperties.SetName(text, "Report text");
        var note = new TextBlock
        {
            Text = "This is everything the e-mail will contain - delete any line you like. Your mail app opens with it (a long report goes on your clipboard, to paste there); nothing is sent until you send it there.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Style = (Style)FindResource("Hint"),
        };
        var send = new Button { Content = "Open in my mail app", IsDefault = true, Style = (Style)FindResource("Primary") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(send);
        buttons.Children.Add(cancel);
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(note, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(note);
        layout.Children.Add(buttons);
        layout.Children.Add(text);

        var dialog = new Window
        {
            Title = "Tell us about an unknown owner", Owner = this, Width = 560, Height = 520, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = (Brush)FindResource("Page"), Content = layout,
        };
        const string mailto = "mailto:feedback@protagonistlabs.app?subject=HotkeyScan%20unknown%20owner&body=";
        string url = "";
        Dialog.PaintCaption(dialog);
        send.Click += (_, _) =>
        {
            url = mailto + Uri.EscapeDataString(text.Text.ReplaceLineEndings("\r\n"));
            // Mail apps cut a mailto link somewhere past 2000 characters, and the process list alone is longer,
            // so a long report travels on the clipboard and the e-mail says where it is.
            if (url.Length > 1800)
            {
                try { Clipboard.SetText(text.Text.ReplaceLineEndings("\r\n")); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    Dialog.Show(dialog, "Tell us", "Another program is holding the clipboard. Try again in a moment, or delete some lines so the report fits in the e-mail.", "OK", cancel: false);
                    return;
                }
                url = mailto + Uri.EscapeDataString("The report is on your clipboard: paste it here (Ctrl+V), then send.\r\n\r\n");
            }
            dialog.DialogResult = true;
        };
        if (dialog.ShowDialog() != true) return;

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    // ---------- sweep ----------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        ScanButton.IsEnabled = false;
        var combos = Keys.Sweep().ToList();
        Status.Text = $"probing {combos.Count} combinations…";

        var result = await Task.Run(() =>
        {
            var found = AppScan.DeclaredHotkeys();
            // declared combinations outside the sweep (Alt+Space, a bare F6) are probed too, or they'd read as hooks
            var taken = new HashSet<Combo>();
            foreach (var combo in combos.Concat(found.Where(d => d.Text == null).Select(d => d.Combo)).Distinct())
                if (Win32.TryClaim(combo, out _) == Probe.Taken) taken.Add(combo);
            return (Taken: taken, Declared: found);
        });

        declared = result.Declared;
        var clashes = AppScan.Clashes(declared);
        var byCombo = declared.Where(d => d.Text == null && !clashes.ContainsKey(d.Combo))
            .GroupBy(d => d.Combo).ToDictionary(g => g.Key, g => g.ToList());   // every app on it, not just the first
        var swept = combos.ToHashSet();

        all.Clear();
        int unknown = 0;
        foreach (var combo in combos)
        {
            if (!result.Taken.Contains(combo)) continue;

            if (clashes.ContainsKey(combo)) continue;   // listed once, below
            if (Reserved.TryGet(combo, out var what))
                all.Add(new Row(combo.ToString(), "Windows - " + what, false));
            else if (byCombo.TryGetValue(combo, out var ds))
                all.Add(new Row(combo.ToString(), string.Join("; ", ds.Select(d => $"{d.App} - {d.What}").Distinct()), false));
            else
            {
                all.Add(new Row(combo.ToString(), "owner unknown", true));
                unknown++;
            }
        }

        foreach (var (combo, text) in clashes)
            all.Add(new Row(combo.ToString(), text, false));
        foreach (var (combo, ds) in byCombo)
        {
            bool taken = result.Taken.Contains(combo);
            if (taken && swept.Contains(combo)) continue;   // already listed with the sweep
            all.Add(new Row(combo.ToString(), string.Join("; ", ds.Select(d =>
            {
                string? note = d.Source == AppScan.CardSource ? Held(d, taken) : taken ? null : "keyboard hook, nothing reserved";
                return $"{d.App} - {d.What}" + (note is null ? "" : $"  ({note})");
            }).Distinct()), false));
        }
        foreach (var d in declared.Where(d => d.Text != null))
            all.Add(new Row(d.Text!, $"{d.App} - {d.What}  (keyboard hook - only \"Press it\" can confirm)", false));

        ApplyFilter();
        ScanButton.IsEnabled = true;
        Status.Text = $"{result.Taken.Count(swept.Contains)} of {combos.Count} combinations are taken, {unknown} of them by an owner Windows will not name. "
            + "Double-click a row to load it, then \"Press it\" to see who answers.";
        ShowOffer();
    }

    private KeyMonitor? monitor;

    private void Link_Navigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    /// One monitor at a time: each one installs a keyboard hook.
    private void Monitor_Click(object sender, RoutedEventArgs e)
    {
        if (monitor is { IsVisible: true }) { monitor.Activate(); return; }
        monitor = new KeyMonitor { Owner = this };
        monitor.Show();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (FilterBox == null || OnlyUnknown == null) return;

        string needle = FilterBox.Text.Trim();
        shown.Clear();
        foreach (var row in all)
        {
            if (OnlyUnknown.IsChecked == true && !row.Unknown) continue;
            if (needle.Length > 0
                && !row.Hotkey.Contains(needle, StringComparison.OrdinalIgnoreCase)
                && !row.Owner.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
            shown.Add(row);
        }
    }

    private void Results_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Results.SelectedItem is not Row row) return;
        HotkeyBox.Text = row.Hotkey;
        Check_Click(sender, e);
    }
}
