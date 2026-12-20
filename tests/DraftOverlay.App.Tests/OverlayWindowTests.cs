using System.Diagnostics;
using System.Runtime.InteropServices;
using DraftOverlay.App;
using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;
using DraftOverlay.Core.Pipeline;
using Xunit;

namespace DraftOverlay.App.Tests;

/// <summary>
/// Windows-only tests that need an interactive desktop (run them locally, not on a headless CI agent).
/// They send real mouse input through the OS to prove the overlay never intercepts clicks.
/// </summary>
public class OverlayWindowTests
{
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    private const uint LeftDown = 0x2, LeftUp = 0x4, Wheel = 0x800;

    /// <summary>WinForms needs an STA thread with a message loop.</summary>
    private static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() => { try { body(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "UI test timed out");
        if (error is not null) throw new Exception("UI test failed", error);
    }

    private static void PumpUntil(Func<bool> done, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs) { Application.DoEvents(); Thread.Sleep(10); }
    }

    private static OverlayItem ItemCovering(Rectangle r) => new(1, new RectF(r.X, r.Y, r.Width, r.Height),
        CardStatus.Rated, "Test", "A-", "61.2%", LetterGrade.AMinus.ToColor());

    [Fact]
    public void OverlayWindow_HasClickThroughNoActivateStyles()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            using var overlay = new OverlayForm(new Rectangle(100, 100, 400, 300));
            overlay.Show();
            long ex = NativeMethods.GetWindowLongPtr(overlay.Handle, NativeMethods.GWL_EXSTYLE).ToInt64();
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_TRANSPARENT);
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_LAYERED);
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_NOACTIVATE);
            Assert.NotEqual(0, ex & NativeMethods.WS_EX_TOOLWINDOW);
            Assert.True(overlay.TopMost);
        });
    }

    [Fact]
    public void MouseClicksAndScrolls_PassThroughOverlay_ToTheAppUnderneath()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            var bounds = new Rectangle(200, 200, 500, 400);
            using var target = new Form { StartPosition = FormStartPosition.Manual, Bounds = bounds, TopMost = true, Text = "click target" };
            int clicks = 0, wheels = 0;
            var button = new Button { Dock = DockStyle.Fill, Text = "click me" };
            button.Click += (_, _) => clicks++;
            button.MouseWheel += (_, _) => wheels++;
            target.Controls.Add(button);
            target.Show();
            target.Activate();
            PumpUntil(() => target.Visible);

            using var overlay = new OverlayForm(Screen.FromRectangle(bounds).Bounds);
            overlay.Show();
            // Draw a badge exactly where we will click, i.e. on the opaque part of the overlay.
            var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            overlay.SetItems([ItemCovering(new Rectangle(center.X - 150, center.Y - 200, 300, 420))]);
            PumpUntil(() => false, 300);

            Assert.Equal(button.Handle, WindowFromPoint(center)); // hit-testing skips the overlay
            SetCursorPos(center.X, center.Y);
            mouse_event(LeftDown, 0, 0, 0, UIntPtr.Zero);
            mouse_event(LeftUp, 0, 0, 0, UIntPtr.Zero);
            PumpUntil(() => clicks > 0);
            Assert.Equal(1, clicks);

            button.Focus();
            mouse_event(Wheel, 0, 0, unchecked((uint)-120), UIntPtr.Zero);
            PumpUntil(() => wheels > 0);
            Assert.True(wheels > 0, "Mouse wheel did not reach the app under the overlay");
        });
    }

    [Fact]
    public void ShowingOverlay_DoesNotStealFocus()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            using var target = new Form { StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(250, 250, 300, 200), Text = "focused app" };
            target.Show();
            target.Activate();
            PumpUntil(() => GetForegroundWindow() == target.Handle);
            Assert.Equal(target.Handle, GetForegroundWindow());

            using var overlay = new OverlayForm(Screen.PrimaryScreen!.Bounds);
            overlay.Show();
            overlay.SetItems([ItemCovering(new Rectangle(260, 260, 150, 210))]);
            PumpUntil(() => false, 300);

            Assert.Equal(target.Handle, GetForegroundWindow());
        });
    }

    [Fact]
    public void ScreenCapture_ProducesDownscaledFrame()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bounds = Screen.PrimaryScreen!.Bounds;
        using var capture = new GdiScreenCapture(bounds);
        var frame = capture.Capture();
        Assert.NotNull(frame);
        Assert.InRange(frame!.Image.Height, 300, 1100);
        Assert.Equal(bounds.X, frame.OriginX);
    }
}

public class ProcessLifecycleTests
{
    private static string ExePath => Path.Combine(AppContext.BaseDirectory, "DraftOverlay.exe");

    [Fact]
    public void AppOpens_AndClosingTheWindowEndsTheProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var p = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
        try
        {
            var sw = Stopwatch.StartNew();
            while (p.MainWindowHandle == IntPtr.Zero && sw.Elapsed < TimeSpan.FromSeconds(20))
            {
                Thread.Sleep(100);
                p.Refresh();
            }
            Assert.NotEqual(IntPtr.Zero, p.MainWindowHandle);

            Assert.True(p.CloseMainWindow());
            Assert.True(p.WaitForExit(10_000), "Process kept running in the background after its window was closed");
            Assert.Equal(0, p.ExitCode);
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void SecondLaunch_DoesNotStartAnotherOverlay()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var first = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
        try
        {
            first.WaitForInputIdle(20_000);
            using var second = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
            // The second instance shows an "already running" message box; close it and confirm it exits with code 1.
            second.WaitForInputIdle(10_000);
            second.CloseMainWindow();
            Assert.True(second.WaitForExit(10_000));
            Assert.Equal(1, second.ExitCode);
        }
        finally
        {
            first.CloseMainWindow();
            if (!first.WaitForExit(10_000)) first.Kill(entireProcessTree: true);
        }
    }
}
