using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using DraftOverlay.Core.Data;

namespace DraftOverlay.App;

public partial class App : Application
{
    private Mutex? _onlyOne;
    private HttpClient? _http;

    /// <summary>Raised (on any thread) when a download is retried, so the window can say so.</summary>
    internal static event Action<string>? Retrying;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Two overlays would draw over each other. A second start brings the first window forward and exits.
        _onlyOne = new Mutex(true, @"Local\MtgDraftOverlay.SingleInstance", out bool first);
        if (!first)
        {
            ShowRunningInstance();
            Shutdown(1);
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show($"MTG Draft Overlay has to close.\n\n{args.Exception.Message}", "MTG Draft Overlay",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };

        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }) { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MtgDraftOverlay/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        var retry = new RetryPolicy
        {
            OnRetry = (attempt, error, wait) => Retrying?.Invoke($"Connection problem ({error.Message}). Trying again in {wait.TotalSeconds:0} s (attempt {attempt + 1})..."),
        };
        var lands = new SeventeenLandsClient(_http, retry, Override("MTG_OVERLAY_17LANDS"));
        var scryfall = new ScryfallClient(_http, retry, Override("MTG_OVERLAY_SCRYFALL"));
        var db = CardDatabase.OpenDefault();
        var loader = new SetLoader(lands, scryfall, db, ImageFile.Decode, Path.Combine(CardDatabase.DefaultFolder, "downloads"));
        MainWindow = new MainWindow(lands, scryfall, loader);
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _http?.Dispose();
        _onlyOne?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Lets the tests point the app at a local server.</summary>
    private static Uri? Override(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } address ? new Uri(address) : null;

    private static void ShowRunningInstance()
    {
        using var me = Process.GetCurrentProcess();
        foreach (var other in Process.GetProcessesByName(me.ProcessName))
        {
            if (other.Id != me.Id && other.MainWindowHandle != 0)
            {
                Win32.ShowWindow(other.MainWindowHandle, Win32.SwRestore);
                Win32.SetForegroundWindow(other.MainWindowHandle);
            }
            other.Dispose();
        }
    }
}
