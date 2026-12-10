using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace StickyNotesDemo;

public static class DesktopIntegration
{
    public const int HotkeyId = 0x5349;
    public const uint HotkeyModifiers = 0x4000 | 0x1 | 0x4; // NOREPEAT + ALT + SHIFT
    public const uint HotkeyKey = 0x57;
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll", SetLastError=true)] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref Rect rect, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, IntPtr arg);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out uint value, int size);

    private delegate bool WindowEnumerator(IntPtr hwnd, IntPtr arg);

    // Window styles are 32-bit values on both x86 and x64.
    [DllImport("user32.dll", ExactSpelling=true, SetLastError=true)]
    private static extern int GetWindowLongW(IntPtr hwnd, int index);

    [DllImport("user32.dll", ExactSpelling=true, SetLastError=true)]
    private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);

    internal static void ConfigureNoteWindow(IntPtr hwnd)
        => UpdateExtendedStyle(hwnd, ToolWindow, 0x40000); // Remove WS_EX_APPWINDOW.

    internal static void SetNoteMousePassthrough(IntPtr hwnd, bool enabled)
    {
        const int passthrough = 0x20 | NoActivate; // TRANSPARENT (layered window) | NOACTIVATE
        UpdateExtendedStyle(hwnd, enabled ? passthrough : 0, enabled ? 0 : passthrough);
    }

    private const int ExtendedStyle = -20, Topmost = 0x8, ToolWindow = 0x80, NoActivate = 0x08000000;
    private static int ReadExtendedStyle(IntPtr hwnd)
    {
        var style = GetWindowLongW(hwnd, ExtendedStyle);
        if (style == 0 && Marshal.GetLastWin32Error() != 0) throw new Win32Exception();
        return style;
    }

    internal static bool IsTopmost(IntPtr hwnd) => (ReadExtendedStyle(hwnd) & Topmost) != 0;

    internal static void EnsureNoteTopmost(IntPtr hwnd)
    {
        if (!IsTopmost(hwnd) && !PlaceNoteAfter(hwnd, new IntPtr(-1)))
            throw new Win32Exception();
    }

    private static bool PlaceNoteAfter(IntPtr hwnd, IntPtr after)
    {
        const uint keepBoundsAndFocus = 0x1 | 0x2 | 0x10 | 0x200; // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
        return SetWindowPos(hwnd, after, 0, 0, 0, 0, keepBoundsAndFocus);
    }

    internal readonly record struct StackedWindow(IntPtr Handle, Rect Bounds, bool IsNote, bool Topmost);

    internal static void RestoreNoteOrder(IReadOnlySet<IntPtr> openNotes)
    {
        if (openNotes.Count == 0) return;
        var order = new List<StackedWindow>();
        var shell = GetShellWindow();
        int remaining = openNotes.Count;
        EnumWindows((hwnd, _) =>
        {
            var note = openNotes.Contains(hwnd);
            if (hwnd != shell && IsWindowVisible(hwnd) && !IsIconic(hwnd))
            {
                var style = GetWindowLongW(hwnd, ExtendedStyle);
                var topmost = (style & Topmost) != 0;
                if (note || topmost || (style & (ToolWindow | NoActivate)) == 0)
                {
                    DwmGetWindowAttribute(hwnd, 14, out var cloaked, sizeof(uint)); // DWMWA_CLOAKED
                    if (cloaked == 0 && GetWindowRect(hwnd, out var bounds) &&
                        bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
                        order.Add(new StackedWindow(hwnd, bounds, note, topmost));
                }
            }
            if (note) remaining--;
            return remaining > 0;
        }, IntPtr.Zero);
        RestoreOccludedNotes(order);
    }

    internal static void RestoreOccludedNotes(IReadOnlyList<StackedWindow> order)
    {
        var (cover, lastNote, after) = FindNoteOcclusion(order);
        if (lastNote < 0) return;
        // The preceding window may have closed or lost its topmost status since enumeration.
        if (after != new IntPtr(-1) && (GetWindowLongW(after, ExtendedStyle) & Topmost) == 0) return;
        for (int index = cover + 1; index <= lastNote; index++)
        {
            var window = order[index];
            if (!window.IsNote) continue;
            if (!PlaceNoteAfter(window.Handle, after)) return;
            after = window.Handle;
        }
    }

    internal static (int Cover, int LastNote, IntPtr After) FindNoteOcclusion(IReadOnlyList<StackedWindow> order)
    {
        int cover = order.Count;
        int lastNote = -1;
        for (int noteIndex = order.Count - 1; noteIndex > 0; noteIndex--)
        {
            var note = order[noteIndex];
            if (!note.IsNote) continue;
            for (int index = 0; index < noteIndex && index < cover; index++)
            {
                var window = order[index];
                if (window.IsNote || window.Topmost || !Overlaps(window.Bounds, note.Bounds)) continue;
                cover = index;
                if (lastNote < 0) lastNote = noteIndex;
                break;
            }
        }

        // Keep the notes in their existing order, behind any topmost windows already above the cover.
        var after = new IntPtr(-1); // HWND_TOPMOST
        for (int index = cover - 1; lastNote >= 0 && index >= 0; index--)
        {
            if (!order[index].Topmost) continue;
            after = order[index].Handle;
            break;
        }
        return (cover, lastNote, after);
    }

    private static bool Overlaps(Rect a, Rect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private static void UpdateExtendedStyle(IntPtr hwnd, int add, int remove)
    {
        var style = ReadExtendedStyle(hwnd);
        if (SetWindowLongW(hwnd, ExtendedStyle, (style | add) & ~remove) == 0 &&
            Marshal.GetLastWin32Error() != 0) throw new Win32Exception();

        const uint refreshFrame = 0x20 | 0x1 | 0x2 | 0x4 | 0x10; // FRAMECHANGED, NOSIZE, NOMOVE, NOZORDER, NOACTIVATE
        if (!SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, refreshFrame)) throw new Win32Exception();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    internal static System.Drawing.Size TrayIconSize()
    {
        const int smallIconWidth = 49;
        const int smallIconHeight = 50;
        var taskbar = FindWindowW("Shell_TrayWnd", null);
        var dpi = GetDpiForWindow(taskbar);
        if (dpi == 0)
            return System.Windows.Forms.SystemInformation.SmallIconSize;

        return new System.Drawing.Size(
            GetSystemMetricsForDpi(smallIconWidth, dpi),
            GetSystemMetricsForDpi(smallIconHeight, dpi));
    }

    public static Rect CenteredBounds(Point center, Rect work, int width, int height)
    {
        var workWidth = work.Right - work.Left;
        var workHeight = work.Bottom - work.Top;
        if (width == height)
        {
            var side = Math.Min(width, Math.Min(workWidth, workHeight));
            width = height = side;
        }
        else
        {
            width = Math.Min(width, workWidth);
            height = Math.Min(height, workHeight);
        }
        var left = Math.Clamp(center.X - width / 2, work.Left, work.Right - width);
        var top = Math.Clamp(center.Y - height / 2, work.Top, work.Bottom - height);
        return new Rect { Left=left, Top=top, Right=left+width, Bottom=top+height };
    }

    internal static void PlaceAtCursor(Window2 window)
    {
        if (!GetCursorPos(out var point)) throw new Win32Exception();
        PlaceAtPoint(window, point);
    }

    internal static void PlaceAtPoint(Window2 window, Point point)
    {
        var monitor = MonitorFromPoint(point, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) throw new Win32Exception();
        Marshal.ThrowExceptionForHR(GetDpiForMonitor(monitor, 0, out var dpiX, out var dpiY));
        var width = Math.Min((int)Math.Round(Math.Max(window.Width, window.MinWidth) * dpiX / 96), info.Work.Right - info.Work.Left);
        var display = new NoteDisplay(default, info.Work, dpiY / 96.0, window.HeightLimitPercent);
        var paperHeight = window.MeasurePaperHeight(width * 96.0 / dpiX, display.AvailablePaperHeight);
        var bounds = CenteredBounds(point, info.Work, width, window.HeightForContent(display, paperHeight));
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (!SetWindowPos(hwnd, new IntPtr(-1), bounds.Left, bounds.Top, bounds.Right-bounds.Left, bounds.Bottom-bounds.Top, 0x10))
            throw new Win32Exception();
    }

    internal static Rect VisibleBounds(Rect bounds, Rect work)
    {
        if (bounds.Left < work.Right && bounds.Right > work.Left && bounds.Top < work.Bottom && bounds.Bottom > work.Top)
            return bounds;
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        return CenteredBounds(new Point { X = bounds.Left + width / 2, Y = bounds.Top + height / 2 }, work, width, height);
    }

    internal static System.Windows.Point PointInWindow(IntPtr window, IntPtr position)
    {
        if (!GetWindowRect(window, out var bounds)) throw new Win32Exception();
        var x = unchecked((short)position.ToInt64());
        var y = unchecked((short)(position.ToInt64() >> 16));
        var scale = GetDpiForWindow(window) / 96.0;
        return new System.Windows.Point((x - bounds.Left) / scale, (y - bounds.Top) / scale);
    }

    internal readonly record struct NoteDisplay(Rect Bounds, Rect Work, double Scale, int HeightLimitPercent = NoteSettings.MaxNoteHeightPercent)
    {
        private const double MinimumPaperHeight = 160;
        private int WorkHeight => Work.Bottom - Work.Top;
        private int MinimumWindowHeight => Math.Min(WorkHeight, (int)Math.Ceiling(MinimumPaperHeight * Scale) + 2 * BarPixels);
        internal double Width => (Bounds.Right - Bounds.Left) / Scale;
        internal int BarPixels => Math.Min((int)Math.Round(NoteChrome.BarHeight * Scale), (WorkHeight - 1) / 2);
        internal int MaximumWindowHeight => Math.Max(MinimumWindowHeight, WorkHeight * HeightLimitPercent / 100);
        internal double AvailablePaperHeight => PaperHeight(MaximumWindowHeight);
        internal double PaperHeight(int windowHeight) => (windowHeight - 2 * BarPixels) / Scale;

        internal int WindowHeight(double contentHeight, double? manualMinimumHeight = null, double minimumPaperHeight = MinimumPaperHeight)
        {
            // Round a saved drag height back to its pixel. Round content up to keep the last line visible.
            var contentPixels = Math.Ceiling(contentHeight * Scale);
            var manualPixels = Math.Round(manualMinimumHeight.GetValueOrDefault() * Scale);
            var maximum = MaximumWindowHeight;
            var minimum = Math.Min(maximum, Math.Ceiling(minimumPaperHeight * Scale) + 2 * BarPixels);
            return (int)Math.Clamp(Math.Max(contentPixels, manualPixels) + 2 * BarPixels, minimum, maximum);
        }

        internal Rect FitWindow(int height, int preferredTop)
        {
            var bar = BarPixels;
            var top = Math.Clamp(preferredTop, Work.Top + bar, Work.Bottom - height + bar) - bar;
            return new Rect { Left = Bounds.Left, Right = Bounds.Right, Top = top, Bottom = top + height };
        }
    }

    internal static NoteDisplay GetNoteDisplay(IntPtr handle, int heightLimitPercent = NoteSettings.MaxNoteHeightPercent)
    {
        if (!GetWindowRect(handle, out var bounds)) throw new Win32Exception();
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromRect(ref bounds, 2), ref info)) throw new Win32Exception();
        return new NoteDisplay(bounds, info.Work, GetDpiForWindow(handle) / 96.0, heightLimitPercent);
    }

    internal static void SetNoteBounds(IntPtr handle, Rect bounds)
    {
        if (!SetWindowPos(handle, IntPtr.Zero, bounds.Left, bounds.Top, bounds.Right - bounds.Left,
                bounds.Bottom - bounds.Top, 0x4 | 0x10)) throw new Win32Exception(); // NOZORDER | NOACTIVATE
    }

    internal static void SetNotePosition(IntPtr handle, int left, int top)
    {
        if (!SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0,
                0x1 | 0x4 | 0x10)) throw new Win32Exception(); // NOSIZE | NOZORDER | NOACTIVATE
    }

}
