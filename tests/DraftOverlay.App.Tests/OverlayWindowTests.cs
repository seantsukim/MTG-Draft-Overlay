using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DraftOverlay.App;
using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;
using DraftOverlay.Core.Pipeline;
using Xunit;

namespace DraftOverlay.App.Tests;

/// <summary>
/// Windows-only tests that need an interactive desktop (run them locally, not on a headless build agent). They send
/// real mouse input through Windows to prove the overlay never takes clicks or focus.
/// </summary>
public class OverlayWindowTests
{
    [StructLayout(LayoutKind.Sequential)] private struct Pt { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, nint extra);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Pt p);
    private const uint LeftDown = 0x2, LeftUp = 0x4, Wheel = 0x800;

    /// <summary>WPF needs an STA thread with a dispatcher.</summary>
    internal static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "UI test timed out");
        if (error is not null) throw new Exception("UI test failed", error);
    }

    internal static void PumpUntil(Func<bool> done, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static Win32.Rect Primary => Win32.GetScreens()[0].Bounds;

    private static OverlayItem ItemCovering(double x, double y, double w, double h) => new(1, new RectF((float)x, (float)y, (float)w, (float)h),
        CardStatus.Rated, "Test", "A-", "61.2%", LetterGrade.AMinus.ToColor());

    [Fact]
    public void OverlayWindow_HasClickThroughNoActivateStyles_AndIsHiddenFromCapture()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            var overlay = new OverlayWindow(new Win32.Rect(100, 100, 400, 300));
            overlay.Prepare();
            long ex = Win32.GetWindowLongPtr(overlay.Handle, Win32.GwlExStyle);
            Assert.NotEqual(0, ex & Win32.WsExTransparent);
            Assert.NotEqual(0, ex & Win32.WsExLayered);
            Assert.NotEqual(0, ex & Win32.WsExNoActivate);
            Assert.NotEqual(0, ex & Win32.WsExToolWindow);
            Assert.True(overlay.Topmost);
            Assert.False(overlay.ShowInTaskbar);
            Assert.True(overlay.HiddenFromCapture);
            overlay.Close();
        });
    }

    [Fact]
    public void OverlayWindow_IsHiddenWhileThereAreNoCards()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            var area = Primary;
            var overlay = new OverlayWindow(area);
            overlay.Show([]);
            Assert.False(overlay.IsVisible);
            overlay.Show([ItemCovering(area.Left + 50, area.Top + 50, 200, 280)]);
            Assert.True(overlay.IsVisible);
            overlay.Show([]);
            Assert.False(overlay.IsVisible);
            overlay.Close();
        });
    }

    [Fact]
    public void MouseClicksAndScrolls_PassThroughOverlay_ToTheAppUnderneath()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            int clicks = 0, wheels = 0;
            var button = new Button { Content = "click me" };
            button.Click += (_, _) => clicks++;
            button.PreviewMouseWheel += (_, _) => wheels++;
            // WPF positions windows in device-independent units; at 100% scaling those are pixels. Read back the real place.
            var target = new Window { Left = 200, Top = 200, Width = 500, Height = 400, Topmost = true, Title = "click target", Content = button, WindowStartupLocation = WindowStartupLocation.Manual };
            target.Show();
            target.Activate();
            PumpUntil(() => target.IsActive);
            var topLeft = button.PointToScreen(new Point(0, 0));
            var bottomRight = button.PointToScreen(new Point(button.ActualWidth, button.ActualHeight));
            int cx = (int)((topLeft.X + bottomRight.X) / 2), cy = (int)((topLeft.Y + bottomRight.Y) / 2);

            var overlay = new OverlayWindow(Primary);
            // A badge exactly where we click: the drawn, non-transparent part of the overlay.
            overlay.Show([ItemCovering(cx - 150, cy - 200, 300, 420)]);
            PumpUntil(() => false, 300);

            var under = WindowFromPoint(new Pt { X = cx, Y = cy });
            Assert.NotEqual(overlay.Handle, under); // hit-testing skips the overlay
            SetCursorPos(cx, cy);
            mouse_event(LeftDown, 0, 0, 0, 0);
            mouse_event(LeftUp, 0, 0, 0, 0);
            PumpUntil(() => clicks > 0);
            Assert.Equal(1, clicks);

            mouse_event(Wheel, 0, 0, unchecked((uint)-120), 0);
            PumpUntil(() => wheels > 0);
            Assert.True(wheels > 0, "Mouse wheel did not reach the app under the overlay");
            overlay.Close();
            target.Close();
        });
    }

    [Fact]
    public void ShowingOverlay_DoesNotStealFocus()
    {
        if (!OperatingSystem.IsWindows()) return;
        RunSta(() =>
        {
            var target = new Window { Left = 250, Top = 250, Width = 300, Height = 200, Title = "focused app", WindowStartupLocation = WindowStartupLocation.Manual };
            target.Show();
            target.Activate();
            PumpUntil(() => target.IsActive);
            var targetHandle = new System.Windows.Interop.WindowInteropHelper(target).Handle;
            Assert.Equal(targetHandle, GetForegroundWindow());

            var area = Primary;
            var overlay = new OverlayWindow(area);
            overlay.Show([ItemCovering(area.Left + 260, area.Top + 260, 150, 210)]);
            PumpUntil(() => false, 300);

            Assert.Equal(targetHandle, GetForegroundWindow());
            Assert.True(target.IsActive);
            overlay.Close();
            target.Close();
        });
    }

    [Fact]
    public void ScreenCapture_ProducesAColourFrame_InScreenCoordinates()
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Primary;
        using var capture = new ScreenCapture(area);
        var frame = capture.Capture();
        Assert.NotNull(frame);
        Assert.NotNull(frame!.Chroma);
        Assert.Equal(area.Width / capture.Factor, frame.Image.Width);
        Assert.Equal(area.Left, frame.OriginX);
        Assert.InRange(frame.Image.Height, 400, 1440);
    }

    [Fact]
    public void Badges_ShortenTheirText_OnSmallCards()
    {
        var item = ItemCovering(0, 0, 200, 280) with { FromAllDecks = true };
        Assert.Equal(("A-", "61.2% all"), LabelLayer.TextFor(item, 200));
        Assert.Equal(("A-", "61%"), LabelLayer.TextFor(item, 100));
        Assert.Equal(("A-", null), LabelLayer.TextFor(item, 60));
        var unknown = item with { Status = CardStatus.Unidentified, Label = "?", SubLabel = null };
        Assert.Equal(("?", null), LabelLayer.TextFor(unknown, 200));
    }
}

public class ProcessLifecycleTests
{
    private static string ExePath => Path.Combine(AppContext.BaseDirectory, "DraftOverlay.exe");

    private static void WaitForWindow(Process p)
    {
        var sw = Stopwatch.StartNew();
        while (p.MainWindowHandle == 0 && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            Thread.Sleep(100);
            p.Refresh();
        }
        Assert.NotEqual(0, p.MainWindowHandle);
    }

    [Fact]
    public void AppOpens_AndClosingTheWindowEndsTheProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var p = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
        try
        {
            WaitForWindow(p);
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
    public void SecondLaunch_BringsTheFirstForward_AndExits()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var first = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
        try
        {
            WaitForWindow(first);
            using var second = Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false })!;
            Assert.True(second.WaitForExit(10_000), "A second copy kept running");
            Assert.Equal(1, second.ExitCode);
            Assert.False(first.HasExited);
        }
        finally
        {
            first.CloseMainWindow();
            if (!first.WaitForExit(10_000)) first.Kill(entireProcessTree: true);
        }
    }
}
