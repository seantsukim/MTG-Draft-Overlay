using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Navigation;
using DraftOverlay.Core.Data;
using Microsoft.Win32;

namespace DraftOverlay.App;

/// <summary>A 17Lands format with a public file for the chosen set.</summary>
internal sealed record FormatChoice(string Id, long? Size)
{
    public override string ToString() => Id switch
    {
        "PremierDraft" => "Premier Draft",
        "TradDraft" => "Traditional Draft (Bo3)",
        "QuickDraft" => "Quick Draft",
        "PickTwoDraft" => "Pick-Two Draft",
        "Sealed" => "Sealed",
        "TradSealed" => "Traditional Sealed (Bo3)",
        _ => Id,
    };
}

/// <summary>
/// Control window: choose a set, format, display and (optionally) deck colours, then start. Closing it ends the
/// program: the overlay, its capture thread and every download stop with it.
/// </summary>
public partial class MainWindow : Window
{
    private const int HotkeyToggle = 1, HotkeyQuit = 2;
    private static readonly Brush Green = Frozen(0x22, 0xC5, 0x5E), Grey = Frozen(0x7C, 0x85, 0x94), Blue = Frozen(0x60, 0xA5, 0xFA);

    private readonly SeventeenLandsClient _lands;
    private readonly ScryfallClient _scryfall;
    private readonly SetLoader _loader;
    private Settings _settings = Settings.Load();
    private CancellationTokenSource _work = new();
    private OverlaySession? _session;
    private LoadedSet? _loaded;
    private RatingsView? _ratings; // of _loaded, for _colors
    private DeckColors _colors;
    private bool _filling;
    private nint _handle;

    private enum State { Busy, NeedsSets, NeedsFormats, Ready, Running }
    private State _state = State.Busy;

    internal MainWindow(SeventeenLandsClient lands, ScryfallClient scryfall, SetLoader loader)
    {
        (_lands, _scryfall, _loader) = (lands, scryfall, loader);
        InitializeComponent();
        App.Retrying += OnRetrying;
        FillScreens();
        ShowColors();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Loaded += async (_, _) => await LoadSetsAsync();
    }

    internal OverlaySession? Session => _session;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_handle)!.AddHook(OnMessage);
        bool toggle = Win32.RegisterHotKey(_handle, HotkeyToggle, Win32.ModControl | Win32.ModAlt | Win32.ModNoRepeat, 0x4F); // O
        bool quit = Win32.RegisterHotKey(_handle, HotkeyQuit, Win32.ModControl | Win32.ModAlt | Win32.ModNoRepeat, 0x51);   // Q
        if (!toggle || !quit) Log("Another program already uses Ctrl+Alt+O or Ctrl+Alt+Q; use this window instead.");
    }

    protected override void OnClosed(EventArgs e)
    {
        App.Retrying -= OnRetrying;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        Win32.UnregisterHotKey(_handle, HotkeyToggle);
        Win32.UnregisterHotKey(_handle, HotkeyQuit);
        _work.Cancel();
        StopSession();
        base.OnClosed(e);
    }

    // ---- Steps ----

    private Task LoadSetsAsync() => RunAsync("Getting the list of sets from Scryfall...", State.NeedsSets, async cancel =>
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var sets = (await Task.Run(() => _scryfall.GetDraftSetsAsync(today, cancel), cancel)).ToList();
        cancel.ThrowIfCancellationRequested();
        // Without a saved choice: the newest set old enough for 17Lands to have published its data (about 3 weeks).
        var settled = sets.FirstOrDefault(s => s.Released is { } d && d <= today.AddDays(-21));
        Fill(SetBox, sets, sets.FirstOrDefault(s => s.Code == _settings.SetCode) ?? settled ?? sets.FirstOrDefault());
        Log($"{sets.Count} draftable sets listed.");
        await LoadFormatsAsync();
    });

    private Task LoadFormatsAsync()
    {
        if (SetBox.SelectedItem is not DraftSet set) return Task.CompletedTask;
        Fill(FormatBox, new List<FormatChoice>(), null);
        return RunAsync($"Checking which {set.Code} data 17Lands has published...", State.NeedsFormats, async cancel =>
        {
            List<FormatChoice> formats;
            try
            {
                var files = await Task.Run(() => _lands.FindFilesAsync(set.Code, cancel), cancel);
                formats = files.Select(f => new FormatChoice(f.Format, f.Size)).ToList();
            }
            catch (HttpRequestException e)
            {
                // Offline: offer every format; data saved by an earlier run is used if there is any.
                Log($"17Lands could not be reached ({e.Message}). Saved data will be used if there is any.");
                formats = SeventeenLandsClient.Formats.Select(f => new FormatChoice(f, null)).ToList();
            }
            cancel.ThrowIfCancellationRequested();
            Fill(FormatBox, formats, formats.FirstOrDefault(f => f.Id == _settings.Format) ?? formats.FirstOrDefault());
            if (formats.Count > 0) Enter(State.Ready, "Ready. Start the overlay, then open your draft.");
            else Enter(State.NeedsFormats, $"17Lands has not published data for {set.Code} yet. For a new set that usually " +
                                           "happens a few weeks after release. Choose an older set, or try again later.");
        });
    }

    private Task StartAsync()
    {
        if (SetBox.SelectedItem is not DraftSet set || FormatBox.SelectedItem is not FormatChoice format || ScreenBox.SelectedItem is not Screen screen)
            return Task.CompletedTask;
        _settings = new Settings(set.Code, format.Id, screen.Device);
        _settings.Save();
        return RunAsync($"Loading {set.Code} {format}...", State.Ready, async cancel =>
        {
            if (_loaded is null || _loaded.SetCode != set.Code || _loaded.Format != format.Id)
            {
                _loaded = null;
                var progress = new Progress<LoadProgress>(p =>
                {
                    if (cancel.IsCancellationRequested || _state != State.Busy) return;
                    Status.Text = p.Message;
                    Progress.IsIndeterminate = p.Fraction is null;
                    Progress.Value = (p.Fraction ?? 0) * 100;
                });
                var loaded = await Task.Run(async () =>
                {
                    var result = await _loader.LoadAsync(set.Code, format.Id, set.BonusSets, progress, cancel);
                    GC.Collect(); // loading needs far more memory than running does; give it back once
                    return result;
                }, cancel);
                cancel.ThrowIfCancellationRequested();
                foreach (var w in loaded.Warnings) Log(w);
                Log($"{loaded.SetCode} {format}: {loaded.Totals.TotalGames:N0} games, {loaded.Index.ReferenceCount} card pictures.");
                _loaded = loaded;
            }
            _ratings = _loaded.RatingsFor(_colors);
            var session = new OverlaySession(_loaded, _ratings, screen);
            _session = session;
            session.CardsChanged += (_, _) => ShowRunning();
            session.Failed += e =>
            {
                Log($"Screen capture failed: {e.Message}");
                StopSession();
                Enter(State.Ready, $"The overlay stopped because the screen could not be read ({e.Message}). Press Start to try again.", failed: true);
            };
            if (!session.HiddenFromCapture) Log("Windows could not keep the overlay out of screen captures (needs Windows 10 2004 or later).");
            Enter(State.Running, "");
            ShowRunning();
        });
    }

    /// <summary>Runs one step at a time. Starting a step cancels the previous one; a failure leaves a "Try again" button.</summary>
    private async Task RunAsync(string message, State onFailure, Func<CancellationToken, Task> step)
    {
        _work.Cancel();
        StopSession();
        var work = _work = new CancellationTokenSource();
        Enter(State.Busy, message);
        try { await step(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { } // replaced by a newer step
        catch (Exception e) when (e is not OperationCanceledException || !work.IsCancellationRequested)
        {
            string text = e switch
            {
                NoGameDataException => e.Message,
                HttpRequestException => $"{e.Message} Check your internet connection and try again.",
                OperationCanceledException => "The connection timed out. Check your internet connection and try again.",
                _ => $"Something went wrong: {e.Message}",
            };
            Log(e.ToString());
            if (!work.IsCancellationRequested) Enter(onFailure, text, failed: true);
        }
    }

    private void StopSession()
    {
        _session?.Dispose();
        _session = null;
    }

    // ---- Display ----

    private void Enter(State state, string message, bool failed = false)
    {
        _state = state;
        Status.Text = message;
        Status.Foreground = failed ? (Brush)FindResource("Danger") : (Brush)FindResource("Ink");
        Progress.Visibility = state == State.Busy ? Visibility.Visible : Visibility.Collapsed;
        Progress.IsIndeterminate = true;
        StartButton.Content = state switch
        {
            State.Busy => "Cancel",
            State.Running => "Stop overlay",
            _ when failed || state != State.Ready => "Try again",
            _ => "Start overlay",
        };
        StartButton.IsEnabled = true;
        (StateDot.Fill, StateText.Text) = state switch
        {
            State.Running => (Green, "Running"),
            State.Busy => (Blue, "Working"),
            _ => (Grey, "Off"),
        };
        ShowColors();
    }

    private void ShowRunning()
    {
        if (_state != State.Running || _loaded is not { } set || _session is not { } session) return;
        int named = session.Named, unknown = session.Unknown;
        string cards = (named, unknown) switch
        {
            (0, 0) => "Watching the screen. No Magic cards visible right now.",
            (_, 0) => $"Labelling {named} {(named == 1 ? "card" : "cards")}.",
            _ => $"Labelling {named + unknown} cards; {unknown} not recognized (marked ?).",
        };
        string source = $"{set.Totals.TotalGames:N0} games" + (set.Published is { } date ? $", updated {date.LocalDateTime:d MMM yyyy}" : "");
        string gaps = set.MissingPictures > 0 ? $" {set.MissingPictures} card pictures could not be downloaded; those cards show ?." : "";
        Status.Text = $"{cards}\n{set.SetCode} {FormatBox.SelectedItem}: {source}.{gaps}";
    }

    /// <summary>Says in words which decks the numbers come from, and how many games that is.</summary>
    private void ShowColors()
    {
        string decks = _colors.Describe();
        if (_state != State.Running || _ratings is not { } ratings)
        {
            ColorsInfo.Text = _colors == DeckColors.None
                ? "Showing win rates from all decks. Pick your colours to see how cards do in decks like yours."
                : $"{decks}.";
            return;
        }
        string games = ratings.DeckWinRate is { } rate ? $"{decks}: {ratings.Games:N0} games, {rate:P1} won." : $"{decks}: no games.";
        bool fallbacks = ratings.All.Any(r => r.FromAllDecks);
        ColorsInfo.Text = games + (ratings.TooFewGames ? " Too few for card ratings, so cards show all decks instead."
            : fallbacks ? " Cards marked “all” have too few games here and show all decks." : "");
    }

    private void FillScreens()
    {
        var screens = Win32.GetScreens();
        Fill(ScreenBox, screens, screens.FirstOrDefault(s => s.Device == _settings.Screen) ?? screens.FirstOrDefault());
        ScreenBox.Visibility = ScreenLabel.Visibility = screens.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Fill<T>(ComboBox box, List<T> items, T? selected) where T : class
    {
        _filling = true; // choosing on the user's behalf must not start a step
        box.ItemsSource = items;
        box.SelectedItem = selected;
        _filling = false;
    }

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Log(message)); return; }
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void OnRetrying(string message) => Dispatcher.BeginInvoke(() =>
    {
        Log(message);
        if (_state == State.Busy) Status.Text = message;
    });

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // ---- Events ----

    private async void OnStartStop(object sender, RoutedEventArgs e) => await StartOrStopAsync();

    private async Task StartOrStopAsync()
    {
        switch (_state)
        {
            case State.NeedsSets: await LoadSetsAsync(); break;
            case State.NeedsFormats: await LoadFormatsAsync(); break;
            case State.Ready: await StartAsync(); break;
            default:
                _work.Cancel();
                StopSession();
                Enter(FormatBox.HasItems ? State.Ready : State.NeedsFormats, "Stopped.");
                break;
        }
    }

    private nint OnMessage(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message != Win32.WmHotKey) return 0;
        handled = true;
        if (w == HotkeyQuit) Close();
        else if (w == HotkeyToggle && _state is State.Running or State.Ready) _ = StartOrStopAsync();
        return 0;
    }

    private void OnColorsChanged(object sender, RoutedEventArgs e)
    {
        _colors = ColorButtons.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true)
            .Aggregate(DeckColors.None, (colors, button) => colors | (DeckColors)button.Tag);
        if (_loaded is { } set) _ratings = set.RatingsFor(_colors);
        if (_ratings is not null) _session?.Show(_ratings);
        ShowColors();
    }

    private void OnClearColors(object sender, RoutedEventArgs e)
    {
        foreach (var button in ColorButtons.Children.OfType<ToggleButton>()) button.IsChecked = false;
    }

    private async void OnSetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_filling) await LoadFormatsAsync();
    }

    private async void OnFormatChanged(object sender, SelectionChangedEventArgs e) => await RestartIfRunningAsync();
    private async void OnScreenChanged(object sender, SelectionChangedEventArgs e) => await RestartIfRunningAsync();

    private async Task RestartIfRunningAsync()
    {
        if (!_filling && _state == State.Running) await StartAsync();
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(async () =>
    {
        bool running = _state == State.Running;
        FillScreens();
        if (running) await StartAsync();
    });

    private void OnLink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
