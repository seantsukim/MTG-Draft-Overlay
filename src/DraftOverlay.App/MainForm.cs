using System.Net;
using DraftOverlay.Core.Data;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Control window: choose set, format and monitor, load 17Lands + Scryfall data, switch the overlay on/off.
/// Closing this window (or tray "Exit", or Ctrl+Alt+Q) shuts everything down: capture thread stopped, overlay
/// closed, tray icon removed, so nothing is left running in the background.
/// Ctrl+Alt+O shows/hides the overlay from inside a game.
/// </summary>
internal sealed class MainForm : Form
{
    private const int HotkeyToggle = 1, HotkeyQuit = 2;

    private readonly ComboBox _set = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 110 };
    private readonly ComboBox _format = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly ComboBox _monitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Button _load = new() { Text = "Load set", AutoSize = true };
    private readonly CheckBox _enabled = new() { Text = "Overlay on  (Ctrl+Alt+O)", AutoSize = true, Enabled = false };
    private readonly Button _exit = new() { Text = "Exit  (Ctrl+Alt+Q)", AutoSize = true };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Height = 16 };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 36, Text = "Choose a set and press Load set." };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
    private readonly NotifyIcon _tray = new() { Icon = SystemIcons.Application, Text = "MTG Draft Overlay", Visible = true };

    private readonly HttpClient _http;
    private readonly CardDatabase _db;
    private readonly SetLoader _loader;
    private readonly SeventeenLandsClient _lands;
    private readonly OverlayPipeline _pipeline = new();
    private OverlayForm? _overlay;
    private CaptureLoop? _loop;
    private CancellationTokenSource? _loadCts;
    private bool _shuttingDown;

    public MainForm()
    {
        Text = "MTG Draft Overlay - 17Lands";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 330);
        MinimumSize = new Size(560, 330);
        Icon = SystemIcons.Application;

        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MtgDraftOverlay/1.0");
        var retry = new RetryPolicy { OnRetry = (attempt, ex, delay) => Log($"Retry {attempt} in {delay.TotalSeconds:0.0}s: {ex.Message}") };
        _lands = new SeventeenLandsClient(_http, retry);
        _db = CardDatabase.OpenDefault();
        _loader = new SetLoader(_lands, new ScryfallClient(_http, retry), _db, GdiImageDecoder.Decode);

        BuildLayout();
        _format.Items.AddRange([.. SeventeenLandsClient.Formats]);
        _format.SelectedIndex = 0;
        foreach (var s in Screen.AllScreens)
            _monitor.Items.Add(new MonitorChoice(s));
        _monitor.SelectedIndex = Math.Max(0, Array.FindIndex(Screen.AllScreens, s => s.Primary));

        _load.Click += async (_, _) => await LoadSetAsync();
        _enabled.CheckedChanged += (_, _) => ApplyOverlayState();
        _monitor.SelectedIndexChanged += (_, _) => { if (_enabled.Checked) { StopOverlay(); ApplyOverlayState(); } };
        _exit.Click += (_, _) => Close();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Show window", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Toggle overlay", null, (_, _) => ToggleOverlay());
        menu.Items.Add("Exit", null, (_, _) => Close());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
    }

    private void BuildLayout()
    {
        var row1 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        row1.Controls.AddRange([new Label { Text = "Set:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _set,
            new Label { Text = "Format:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _format, _load]);
        var row2 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        row2.Controls.AddRange([new Label { Text = "Monitor:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _monitor]);
        var row3 = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        row3.Controls.AddRange([_enabled, _exit]);

        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8) };
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.Controls.Add(row1);
        table.Controls.Add(row2);
        table.Controls.Add(row3);
        table.Controls.Add(_progress);
        table.Controls.Add(_status);
        table.Controls.Add(_log);
        Controls.Add(table);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        NativeMethods.RegisterHotKey(Handle, HotkeyToggle, NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, (uint)Keys.O);
        NativeMethods.RegisterHotKey(Handle, HotkeyQuit, NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT, (uint)Keys.Q);

        IReadOnlyList<string> sets;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            sets = await _lands.GetExpansionsAsync(cts.Token);
            if (sets.Count == 0) sets = SeventeenLandsClient.FallbackSets;
        }
        catch (Exception ex)
        {
            Log($"Could not list 17Lands sets ({ex.Message}); showing a built-in list. You can also type any set code.");
            sets = SeventeenLandsClient.FallbackSets;
        }
        if (IsDisposed) return;
        _set.Items.Clear();
        _set.Items.AddRange([.. sets]);
        if (_set.Text.Length == 0 && sets.Count > 0) _set.Text = sets[0];
    }

    private async Task LoadSetAsync()
    {
        var set = _set.Text.Trim();
        if (set.Length == 0) { _status.Text = "Enter a set code, e.g. FDN."; return; }
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        _load.Enabled = false;
        var progress = new Progress<LoadProgress>(p =>
        {
            _status.Text = p.Message;
            _progress.Style = p.Total == 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            if (p.Total > 0) { _progress.Maximum = p.Total; _progress.Value = Math.Min(p.Done, p.Total); }
        });
        try
        {
            var format = (string)_format.SelectedItem!;
            var result = await Task.Run(() => _loader.LoadAsync(set, format, progress, ct), ct);
            _pipeline.Index = result.Index;
            _loop?.Invalidate();
            foreach (var w in result.Warnings) Log(w);
            _status.Text = $"{result.Index.SetCode} {format}: {result.ReferenceCards} cards recognisable, {result.RatedCards} with a grade.";
            _enabled.Enabled = true;
            _enabled.Checked = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _status.Text = $"Loading {set} failed: {ex.Message}";
            Log(ex.ToString());
        }
        finally
        {
            if (!IsDisposed)
            {
                _load.Enabled = true;
                _progress.Style = ProgressBarStyle.Continuous;
            }
        }
    }

    private void ToggleOverlay()
    {
        if (_enabled.Enabled) _enabled.Checked = !_enabled.Checked;
    }

    private void ApplyOverlayState()
    {
        if (_shuttingDown) return;
        if (!_enabled.Checked) { StopOverlay(); return; }
        if (_loop is not null) return;
        var screen = ((MonitorChoice)_monitor.SelectedItem!).Screen;
        _overlay = new OverlayForm(screen.Bounds);
        _overlay.Show();
        if (!_overlay.ExcludedFromCapture)
            Log("Note: Windows did not allow excluding the overlay from screen capture (needs Windows 10 2004+). Detection may be less reliable.");
        var overlay = _overlay;
        _loop = new CaptureLoop(new GdiScreenCapture(screen.Bounds), _pipeline, overlay.SetItems);
        _loop.Error += ex => BeginInvokeSafe(() => _status.Text = $"Capture error: {ex.Message}");
        _loop.Start();
    }

    private void StopOverlay()
    {
        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            // Joins the capture thread (bounded wait) so it can never outlive the window.
            loop.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(4));
        }
        _overlay?.Close();
        _overlay?.Dispose();
        _overlay = null;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            if (m.WParam == HotkeyToggle) ToggleOverlay();
            else if (m.WParam == HotkeyQuit) Close();
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _shuttingDown = true;
        _loadCts?.Cancel();
        StopOverlay();
        NativeMethods.UnregisterHotKey(Handle, HotkeyToggle);
        NativeMethods.UnregisterHotKey(Handle, HotkeyQuit);
        _tray.Visible = false;
        _tray.Dispose();
        _http.Dispose();
        base.OnFormClosing(e);
    }

    private void Log(string message) => BeginInvokeSafe(() =>
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}"));

    private void BeginInvokeSafe(Action a)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(a); } catch (InvalidOperationException) { }
    }

    private sealed record MonitorChoice(Screen Screen)
    {
        public override string ToString() =>
            $"{(Screen.Primary ? "Primary" : "Monitor")} {Screen.Bounds.Width}x{Screen.Bounds.Height} at {Screen.Bounds.X},{Screen.Bounds.Y}";
    }
}
