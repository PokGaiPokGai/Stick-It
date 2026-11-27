using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using StickyNotesDemo;

internal static partial class Checks
{
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr handle, uint command);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr handle);

    private static bool Above(IntPtr upper, IntPtr lower)
    {
        for (var previous = GetWindow(lower, 3); previous != IntPtr.Zero; previous = GetWindow(previous, 3)) // GW_HWNDPREV
            if (previous == upper) return true;
        return false;
    }

    private static void OrderWindow(IntPtr handle, IntPtr after)
    {
        if (!SetWindowPos(handle, after, 0, 0, 0, 0, 0x213)) // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
            throw new Win32Exception();
    }

    private static void ShowOrdinaryWindow()
    {
        var ordinary = new Window { Left = 60, Top = 60, Width = 550, Height = 500, ShowActivated = false };
        ordinary.Show();
        Console.WriteLine(new WindowInteropHelper(ordinary).Handle.ToInt64());
        Console.Out.Flush();
        // EOF also ends this helper if its parent exits during a failing check.
        var app = Application.Current;
        _ = Task.Run(() => { Console.ReadLine(); app.Dispatcher.BeginInvoke(new Action(app.Shutdown)); });
        app.Run();
    }

    private static void TestPinnedWindowOrder(string desktopName, Action settle)
    {
        using var other = Child("ordinary-window", desktopName);
        var note = new Window2(new NoteData { Left = 120, Top = 160, Width = 220, Markdown = "置顶" });
        try
        {
            var line = other.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            var cover = new IntPtr(long.Parse(line));
            note.Open(activate: false);
            settle();
            var handle = new WindowInteropHelper(note).Handle;
            var bounds = DesktopIntegration.GetNoteDisplay(handle).Bounds;
            var middle = new DesktopIntegration.Point { X = (bounds.Left + bounds.Right) / 2, Y = (bounds.Top + bounds.Bottom) / 2 };
            OrderWindow(cover, 0);
            Assert(IsWindowVisible(cover) && (GetWindowLongW(cover, -20) & 8) == 0 && Above(handle, cover) && WindowFromPoint(middle) == handle,
                "an overlapping ordinary window from another process stays below a restored note");
            ShowWindow(cover, 3); // SW_MAXIMIZE, on the isolated desktop.
            settle();
            Assert(IsZoomed(cover) && Above(handle, cover) && WindowFromPoint(middle) == handle,
                "maximizing the ordinary app leaves the note visible above it");
            var foreground = GetForegroundWindow();
            var active = GetActiveWindow();

            OrderWindow(handle, cover); // Placing a pin behind a non-topmost HWND removes its native topmost flag.
            Assert(note.Topmost && (GetWindowLongW(handle, -20) & 8) == 0 && Above(cover, handle) && WindowFromPoint(middle) == cover,
                "the ordinary app covers a natively demoted note even though WPF still reports Topmost");
            settle();
            Assert((GetWindowLongW(handle, -20) & 8) != 0 && Above(handle, cover) && WindowFromPoint(middle) == handle,
                "the visible paper recovers its actual position above the ordinary app without a click");

            note.SetMousePassthrough(true);
            OrderWindow(handle, -2);
            settle();
            Assert((GetWindowLongW(handle, -20) & 0x08000028) == 0x08000028 && Above(handle, cover) && WindowFromPoint(middle) == cover,
                "repair during mouse passthrough restores the pin and keeps input going to the ordinary app");
            note.SetMousePassthrough(false);
            Assert(WindowFromPoint(middle) == handle, "ending passthrough makes the still-pinned paper clickable");

            OrderWindow(handle, -2);
            note.Close();
            settle();
            Assert(!IsWindowVisible(handle) && !note.Data.IsOpen && WindowFromPoint(middle) == cover,
                "a pending repair leaves an intentionally closed note hidden");
            note.Open(activate: false);
            settle();
            Assert((GetWindowLongW(handle, -20) & 8) != 0 && WindowFromPoint(middle) == handle &&
                   DesktopIntegration.GetNoteDisplay(handle).Bounds.Equals(bounds) &&
                   GetForegroundWindow() == foreground && GetActiveWindow() == active,
                "reopening restores the pin at its saved position without activating the note");

            note.WindowState = WindowState.Minimized;
            OrderWindow(handle, -2);
            settle();
            Assert(note.WindowState == WindowState.Minimized && (GetWindowLongW(handle, -20) & 8) == 0,
                "a minimized note waits until it is restored to repair its pin");
            ShowWindow(handle, 4); // SW_SHOWNOACTIVATE, as for a native restore.
            settle();
            Assert(note.WindowState == WindowState.Normal && Above(handle, cover) && (GetWindowLongW(handle, -20) & 8) != 0 &&
                   WindowFromPoint(middle) == handle,
                "restoring a minimized note recovers its native topmost position without reopening it from the library");
            TestRecoverCoveredNotes(note, cover);
        }
        finally
        {
            note.DisposeWindow();
            other.StandardInput.Close();
            if (!other.WaitForExit(10000) || other.ExitCode != 0) throw new Exception("The ordinary-window helper failed to exit normally.");
        }
    }

    private static void TestNoteOcclusion()
    {
        var bounds = new DesktopIntegration.Rect { Left = 1400, Top = 240, Right = 1615, Bottom = 420 };
        var otherMonitor = new DesktopIntegration.StackedWindow(1, new DesktopIntegration.Rect
            { Left = 20, Top = 20, Right = 1200, Bottom = 700 }, false, false);
        var explorer = new DesktopIntegration.StackedWindow(2, bounds, false, false);
        var frontNote = new DesktopIntegration.StackedWindow(3, bounds, true, true);
        var backNote = new DesktopIntegration.StackedWindow(4, bounds, true, true);
        var overlay = new DesktopIntegration.StackedWindow(5, bounds, false, true);

        Assert(DesktopIntegration.FindNoteOcclusion([otherMonitor, explorer, frontNote, backNote]) == (1, 3, new IntPtr(-1)),
            "detects two overlapping notes below an ordinary window even though both still report WS_EX_TOPMOST");
        Assert(DesktopIntegration.FindNoteOcclusion([otherMonitor, frontNote, explorer, backNote]) == (2, 3, frontNote.Handle),
            "recovers the covered note just below the note already ahead of Explorer");
        Assert(DesktopIntegration.FindNoteOcclusion([overlay, otherMonitor, explorer, frontNote, backNote]) == (2, 4, overlay.Handle),
            "repairs an ordinary blocker while retaining the position of an already higher topmost app");
        Assert(DesktopIntegration.FindNoteOcclusion([overlay, otherMonitor, frontNote, backNote, explorer]).LastNote < 0,
            "leaves notes alone when the only overlaps above them belong to a topmost app");
    }

    private static void TestRecoverCoveredNotes(Window2 upper, IntPtr cover)
    {
        var lower = new Window2(new NoteData { Left = upper.Left, Top = upper.Data.Top, Width = upper.Width, Markdown = "下层" });
        var overlay = new Window { Left = 100, Top = 100, Width = 300, Height = 150, Topmost = true, ShowActivated = false };
        try
        {
            lower.Open(activate: false);
            overlay.Show();
            var front = new WindowInteropHelper(upper).Handle;
            var back = new WindowInteropHelper(lower).Handle;
            var overlayHandle = new WindowInteropHelper(overlay).Handle;
            var handles = new HashSet<IntPtr> { front, back };
            var bounds = DesktopIntegration.GetNoteDisplay(front).Bounds;
            var foreground = GetForegroundWindow();
            var active = GetActiveWindow();
            lower.SetMousePassthrough(true);

            // Win32 clears WS_EX_TOPMOST for an explicit demotion. The captured
            // order with unchanged style bits is covered by TestNoteOcclusion.
            OrderWindow(front, cover);
            OrderWindow(back, front);
            Assert(Above(cover, front) && Above(front, back), "the ordinary app covers both notes on the private desktop");
            DesktopIntegration.RestoreNoteOrder(handles);
            Assert(Above(overlayHandle, front) && Above(front, back) && Above(back, cover) &&
                   DesktopIntegration.IsTopmost(front) && DesktopIntegration.IsTopmost(back),
                "reorders both notes together below an existing topmost app and above the ordinary app");
            Assert(GetForegroundWindow() == foreground && GetActiveWindow() == active &&
                   DesktopIntegration.GetNoteDisplay(front).Bounds.Equals(bounds) && lower.MousePassthrough &&
                   (GetWindowLongW(back, -20) & 0x08000020) == 0x08000020,
                "stack repair preserves activation, note geometry, and native mouse passthrough");

            OrderWindow(cover, -1);
            OrderWindow(overlayHandle, -1);
            DesktopIntegration.RestoreNoteOrder(handles);
            Assert(Above(cover, front) && Above(front, back),
                "the native scan leaves a genuine topmost window above both notes");
            // Replay the captured flags while using real, already-topmost note HWNDs.
            DesktopIntegration.RestoreOccludedNotes([
                new(overlayHandle, bounds, false, true),
                new(cover, bounds, false, false),
                new(front, bounds, true, true),
                new(back, bounds, true, true)
            ]);
            Assert(Above(overlayHandle, front) && Above(front, back) && Above(back, cover) &&
                   DesktopIntegration.IsTopmost(front) && DesktopIntegration.IsTopmost(back) &&
                   GetForegroundWindow() == foreground && GetActiveWindow() == active,
                "replays the captured stale ordering and moves already-topmost note HWNDs without activation");
            OrderWindow(cover, -2);

            upper.Close();
            DesktopIntegration.RestoreNoteOrder(handles);
            Assert(!IsWindowVisible(front), "stack repair leaves a hidden note closed");
        }
        finally
        {
            overlay.Close();
            lower.DisposeWindow();
        }
    }

    private static void TestNoteWindowStyles()
    {
        var foreground = GetForegroundWindow();
        var note = new Window2(new NoteData { Markdown = "**仍可编辑**", Left = 120, Top = 160, Height = 110 });
        var normalWindow = new Window();
        try
        {
            // Create real HWNDs without Show(), activation, tray icons or global hotkeys.
            var handle = new WindowInteropHelper(note).EnsureHandle();
            var style = GetWindowLongW(handle, -20);
            Assert((style & 0x80) != 0 && (style & 0x40000) == 0,
                "note HWND is a tool window without the app-window flag before its first show");
            Assert((style & 0x80000) != 0 && (style & 0x8) != 0 && note.Topmost,
                "tool-window configuration preserves layered transparency and topmost state");
            Assert((style & 0x8000000) == 0 && note.Focusable && Find<RichTextBox>((DependencyObject)note.Content).Focusable,
                "tool notes retain normal activation and a focusable editor");
            Assert(note.Left == 120 && note.Top == 160 && note.Width == 320 && note.Height == 110,
                "configuring the hidden native window preserves the stored geometry until opening fits its content");

            note.Hide();
            Assert(new WindowInteropHelper(note).EnsureHandle() == handle && GetWindowLongW(handle, -20) == style,
                "hiding a note retains its tool-window classification for reopening");
            var normalHandle = new WindowInteropHelper(normalWindow).EnsureHandle();
            var normalStyle = GetWindowLongW(normalHandle, -20);
            Assert((normalStyle & 0x80) == 0 && (normalStyle & 0x40000) != 0,
                "ordinary WPF windows keep their application-window classification");
            Assert(!IsWindowVisible(handle) && !IsWindowVisible(normalHandle) && GetForegroundWindow() == foreground,
                "native window checks show no windows and leave desktop focus unchanged");
        }
        finally
        {
            note.DisposeWindow();
            normalWindow.Close();
        }
    }
}
