namespace DraftOverlay.App;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        // One instance only, so a second launch can never stack invisible overlays.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\MtgDraftOverlay.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("MTG Draft Overlay is already running (see the tray icon).", "MTG Draft Overlay");
            return 1;
        }

        ApplicationConfiguration.Initialize(); // per-monitor DPI aware: screen and overlay coordinates are physical pixels
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "MTG Draft Overlay error", MessageBoxButtons.OK, MessageBoxIcon.Error);

        Application.Run(new MainForm());
        // All worker threads are background threads and were joined on close, so the process ends here.
        return 0;
    }
}
