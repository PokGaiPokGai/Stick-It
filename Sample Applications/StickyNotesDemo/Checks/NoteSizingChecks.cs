using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StickyNotesDemo;

internal static partial class Checks
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(DesktopIntegration.Point point);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, out int value, int size, out int needed);

    // This dedicated process never switches the input desktop. Check UOI_IO on
    // the actual UI thread before constructing or showing any WPF window.
    private static int CheckFittedWindow()
    {
        var name = "StickIt.Height." + Guid.NewGuid().ToString("N");
        return OnNonInputDesktop(name, () =>
        {
            TestFittedWindow(name);
            Console.WriteLine("Passed on an isolated non-input Windows desktop.");
        });
    }

    private static int OnNonInputDesktop(string name, Action run)
    {
        Exception failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                var desktop = CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero,
                    0, 0x0001 | 0x0002 | 0x0040 | 0x0080, IntPtr.Zero);
                if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new Win32Exception();
                if (!GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), 6, out var receivesInput, 4, out _))
                    throw new Win32Exception();
                if (receivesInput != 0) throw new InvalidOperationException("Refusing to test on the user's input desktop.");
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                run();
            }
            catch (Exception error) { failure = error; }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        if (failure == null) return 0;
        Console.Error.WriteLine(failure);
        return 1;
    }

    private static void TestFittedBounds(string temp, string output)
    {
        foreach (var scale in new[] { 1.0, 1.1, 1.25, 1.5, 1.75, 2.0 })
        {
            var work = new DesktopIntegration.Rect { Left = -1920, Top = -1080, Right = 0, Bottom = -40 };
            var bounds = new DesktopIntegration.Rect { Left = -900, Top = -120, Right = -500, Bottom = -45 };
            var display = new DesktopIntegration.NoteDisplay(bounds, work, scale);
            var shortNote = display.FitWindow(display.WindowHeight(32.62), bounds.Top);
            var longNote = display.FitWindow(display.WindowHeight(100000), bounds.Top);
            var minimum = (int)Math.Ceiling(160 * scale);
            var bar = (int)Math.Round(28 * scale);
            var minimumWithBars = minimum + 2 * bar;
            Assert(shortNote.Top == Math.Clamp(bounds.Top - bar, work.Top, work.Bottom - minimumWithBars) &&
                   shortNote.Bottom - shortNote.Top == minimumWithBars &&
                   longNote.Top == work.Top && longNote.Bottom == work.Bottom && longNote.Left == bounds.Left && longNote.Right == bounds.Right,
                $"a short note fits its 160-DIP body plus both full bars and a long note fits the work area at {scale:P0}");
            var limited = display with { HeightLimitPercent = 25 };
            Assert(limited.WindowHeight(100000) == Math.Max(minimumWithBars, (work.Bottom - work.Top) / 4) &&
                   limited.WindowHeight(limited.AvailablePaperHeight) == limited.MaximumWindowHeight,
                $"the height limit includes the toolbars and reserves the minimum body at {scale:P0}");
            var dragged = minimumWithBars + 1;
            Assert(display.WindowHeight(0, display.PaperHeight(dragged)) == dragged,
                $"a saved manual height fits back to the exact dragged pixel at {scale:P0}");
            foreach (var text in new[] { minimum - 1, minimum, minimum + 1 })
            {
                var window = display.FitWindow(display.WindowHeight((text - .25) / scale), -800);
                Assert(window.Bottom - window.Top == Math.Max(minimum, text) + 2 * bar && window.Top + bar == -800,
                    $"the paper starts growing above its own minimum at {scale:P0} with {text}px of content");
            }
        }
        var data = new NoteData { Markdown = "## 今日待办\n\n- [ ] 整理参考\n- [x] 保存修改", Height = 640 };
        var note = new Window2(data);
        try
        {
            var chrome = (NoteChrome)note.Content;
            var h = note.MeasurePaperHeight(200, 900);
            Render(chrome, 200, 216, Path.Combine(output, "fit-reading.png"));
            Assert(33 < h && h < 160 && chrome.SurfaceBounds == new Rect(0, 28, 200, 160),
                "short formatted notes occupy a 200 by 160 sheet between two transparent strips");
            Invoke(note, "BeginEditing");
            var editHeight = note.MeasurePaperHeight(200, 900);
            Render(chrome, 200, 216, Path.Combine(output, "fit-editing.png"));
            Assert(editHeight == h && chrome.SurfaceBounds == new Rect(0, 0, 200, 216) && Math.Abs(note.MeasurePaperHeight(200, 75) - 75) < .1,
                "editing draws a single 200 by 216 sheet with both 28-DIP bars outside the body");
            data.Height = Math.Ceiling(h);
            var store = new NoteStore(Path.Combine(temp, "fitted-notes"));
            store.Save([data]);
            var restored = store.Load().Single();
            Assert(restored.Id == data.Id && restored.Height == data.Height && restored.Markdown == data.Markdown &&
                   restored.ManualMinimumHeight == null && restored.CompactHeight == null,
                "previously saved heights below 160 still load with their original text and identity");
            data.Height = 0;
            store.Save([data]);
            try { store.Load(); throw new Exception("Invalid zero height accepted."); }
            catch (InvalidDataException) { Console.WriteLine("PASS the store still rejects invalid zero heights"); }
        }
        finally { note.DisposeWindow(); }
    }

    private static void TestEditClick(Window2 note, RichTextBox editor, Action settle)
    {
        var chrome = (NoteChrome)note.Content;
        var handle = new WindowInteropHelper(note).Handle;
        var display = DesktopIntegration.GetNoteDisplay(handle);
        var bounds = display.Bounds;
        var behind = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            Left = note.Left, Top = note.Top, Width = note.ActualWidth, Height = note.ActualHeight
        };
        try
        {
            behind.Show();
            settle();
            var other = new WindowInteropHelper(behind).Handle;
            var reading = chrome.SurfaceBounds;
            var top = new DesktopIntegration.Point { X = (bounds.Left + bounds.Right) / 2, Y = bounds.Top + display.BarPixels / 2 };
            var bottom = new DesktopIntegration.Point { X = top.X, Y = bounds.Bottom - display.BarPixels / 2 - 1 };
            var middle = new DesktopIntegration.Point { X = top.X, Y = (bounds.Top + bounds.Bottom) / 2 };
            Assert(WindowFromPoint(top) == other && WindowFromPoint(bottom) == other && WindowFromPoint(middle) == handle,
                "both retracted toolbar strips pass through to the window underneath the reading note");

            var run = ((Paragraph)editor.Document.Blocks.FirstBlock).Inlines.OfType<Run>().First();
            var start = run.ContentStart.GetPositionAtOffset(1).GetCharacterRect(LogicalDirection.Forward);
            var end = run.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
            var origin = editor.TranslatePoint(start.TopLeft, chrome);
            var area = new Int32Rect((int)Math.Ceiling(origin.X), (int)Math.Floor(origin.Y),
                (int)Math.Floor(end.X - start.X), (int)Math.Ceiling(start.Height));
            byte[] TextPixels()
            {
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(chrome.ActualWidth), (int)Math.Ceiling(chrome.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(chrome);
                var bytes = new byte[area.Width * area.Height * 4];
                bitmap.CopyPixels(area, bytes, area.Width * 4, 0);
                return bytes;
            }
            var baseline = TextPixels();
            Assert(Enumerable.Range(0, baseline.Length / 4).Count(i => baseline[4 * i + 2] < 100) > 15,
                "the click sample contains actual text away from the blinking caret");
            int nativeChanges = 0;
            void Moved(object sender, EventArgs e) => nativeChanges++;
            void Resized(object sender, SizeChangedEventArgs e) => nativeChanges++;
            note.LocationChanged += Moved;
            note.SizeChanged += Resized;
            try
            {
                editor.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = run });
                editor.Focus();
                Assert(!editor.IsReadOnly && baseline.SequenceEqual(TextPixels()), "clicking text preserves its pixels immediately on entry");
                var slide = Slide(chrome);
                if (slide != null)
                {
                    foreach (var t in new[] { 0, .15, .5, .9, .999 })
                    {
                        Sample(chrome, slide, t);
                        if (!baseline.SequenceEqual(TextPixels())) throw new Exception($"Text flickered at click frame {t}.");
                    }
                    EndSlide(chrome, slide);
                }
                settle();
                Assert(nativeChanges == 0 && DesktopIntegration.GetNoteDisplay(handle).Bounds.Equals(bounds) && baseline.SequenceEqual(TextPixels()),
                    "a routed text click and keyboard focus retain identical glyph pixels without a native move or resize");
                var expanded = chrome.SurfaceBounds;
                Assert(Math.Abs((reading.Top - expanded.Top) * display.Scale - display.BarPixels) < .01 &&
                       Math.Abs((expanded.Bottom - reading.Bottom) * display.Scale - display.BarPixels) < .01 &&
                       WindowFromPoint(top) == handle && WindowFromPoint(bottom) == handle,
                    "each edge expands by one full toolbar height and the newly drawn strips receive input");
            }
            finally { note.SizeChanged -= Resized; note.LocationChanged -= Moved; }
        }
        finally { behind.Close(); }
    }

    private static void TestFittedWindow(string desktopName)
    {
        var settingsDirectory = Directory.CreateTempSubdirectory("StickIt-Fit-");
        var store = new NoteStore(settingsDirectory.FullName);
        var library = new MainWindow(store);
        var font = (Slider)library.FindName("FontSizeSlider");
        var data = new NoteData { Width = 200, Height = 33, Left = 120, Top = 120, Markdown = "一行待办" };
        var note = (Window2)Invoke(library, "AddNote", data);
        try
        {
            TestPinnedWindowOrder(desktopName, Settle);
            note.Open(activate:false);
            var handle = new WindowInteropHelper(note).Handle;
            var editor = Find<RichTextBox>(note);
            var scroll = Find<ScrollViewer>(editor);
            var thumb = (ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
            int Pixels() => (int)Math.Round(((NoteChrome)note.Content).SurfaceBounds.Height * DesktopIntegration.GetNoteDisplay(handle).Scale);
            void Settle()
            {
                // Allow WPF's real layout, scrolling, queued fitting and smooth
                // expand/collapse transitions to finish on this desktop.
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(280) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
            }
            void Fits(string description)
            {
                var d = DesktopIntegration.GetNoteDisplay(handle);
                var extra = editor.ViewportHeight - editor.ExtentHeight;
                var minViewport = Math.Ceiling(160 * d.Scale) / d.Scale - 24;
                Assert(extra >= -0.02 && Math.Abs(editor.ViewportHeight - Math.Max(minViewport, editor.ExtentHeight)) < 2 &&
                       (thumb.Opacity == 0 || !thumb.IsVisible) &&
                       d.Bounds.Top >= d.Work.Top && d.Bounds.Bottom <= d.Work.Bottom,
                    $"{description} (window={Pixels()}px, extent={editor.ExtentHeight:F2}, viewport={editor.ViewportHeight:F2})");
            }
            var firstHeight = Pixels();
            Settle();
            Fits("an existing one-line note opens at its new minimum without showing a scrollbar");
            var shortHeight = Pixels();
            var screen = DesktopIntegration.GetNoteDisplay(handle);
            var minHeight = (int)Math.Ceiling(160 * screen.Scale);
            var bars = screen.BarPixels;
            Assert(shortHeight == firstHeight && shortHeight == minHeight && data.Height == minHeight / screen.Scale && note.ActualWidth == 200,
                $"the first visible frame restores a 200 by 160 reading body from a legacy height ({firstHeight}px)");
            Assert(data.Top == 120 && Math.Abs(note.Top + bars / screen.Scale - data.Top) < .6,
                "opening a saved note keeps the original reading paper anchor");
            TestEditClick(note, editor, Settle);
            Fits("editing the short note fits its full text and both bars");
            var editHeight = Pixels();
            Assert(editHeight == shortHeight + 2 * bars && note.ActualWidth == 200,
                $"the minimum editing note keeps its full 200 by 160 body and adds a complete toolbar above and below ({editHeight}px)");
            var row = (Paragraph)editor.Document.Blocks.FirstBlock;
            var run = row.Inlines.OfType<Run>().First();
            var moreLines = new Span();
            for (int i = 0; i < 4; i++)
            {
                moreLines.Inlines.Add(new LineBreak());
                moreLines.Inlines.Add(new Run("追加一行"));
            }
            row.Inlines.Add(moreLines);
            Settle();
            Fits("five lines fit in the editing window with no scrollbar");
            Assert(Pixels() == editHeight, "five lines still fit inside the minimum body with both bars fully expanded");
            font.Value = 200;
            Settle();
            var largeHeight = Pixels();
            Assert(largeHeight > editHeight && Math.Abs(largeHeight - 2 * bars - (2 * editor.ExtentHeight + 24) * screen.Scale) <= 1.01 &&
                   scroll.ScrollableHeight < .02 && thumb.Opacity == 0,
                $"200% text refits a 200-wide editing note to its last line without a scrollbar ({largeHeight}px)");
            Invoke(note, "FinishEditing");
            Settle();
            Assert(Pixels() == largeHeight - 2 * bars, "large reading text retains the full travel of both toolbars");
            font.Value = 100;
            Settle();
            Assert(Pixels() == minHeight && data.Height == minHeight / screen.Scale, "reading retracts both full bars to the 160-DIP body");
            TestEditClick(note, editor, Settle);
            row.Inlines.Remove(moreLines);
            Settle();
            Assert(Pixels() == editHeight, "removing the extra lines retains the minimum body and both editing bars");
            note.Width = 320;
            run.Text = string.Concat(Enumerable.Repeat("需要换行的待办内容 ", 35));
            Settle();
            Fits("typing grows the note to fit all of the wrapped lines");
            var wideHeight = Pixels();
            note.Width = 170;
            Settle();
            Fits("narrowing the note refits the lines at the new width");
            Assert(Math.Abs(note.ActualWidth - 200) < .01 && Pixels() > wideHeight,
                "resizing stops at the 200-DIP width and refits the wrapped lines");
            run.Text = "短";
            Settle();
            Fits("deleting text shrinks the editing window again");
            var d = DesktopIntegration.GetNoteDisplay(handle);
            var nearBottom = d.Work.Bottom - Pixels() - 3;
            note.Top += (nearBottom - d.Bounds.Top) / d.Scale;
            Settle();
            var anchor = note.Data.Top;
            run.Text = string.Concat(Enumerable.Repeat("需要换行的待办内容 ", 35));
            Settle();
            Fits("a note near the taskbar grows up far enough to show its last line");
            Assert(Math.Abs(note.Data.Top - anchor) < 1 && note.Top < anchor,
                $"automatic movement preserves the user's anchor (top={note.Top}, saved={data.Top}, anchor={anchor})");
            run.Text = new string('文', 82000);
            Settle();
            d = DesktopIntegration.GetNoteDisplay(handle);
            Assert(d.Bounds.Top == d.Work.Top && d.Bounds.Bottom == d.Work.Bottom && scroll.ScrollableHeight > 0 &&
                   thumb.Opacity == 1 && thumb.IsHitTestVisible,
                "long text reaches exactly the usable monitor height before showing its editing scrollbar");
            var longDocument = editor.Document;
            font.Value = 75;
            Settle();
            Assert(Pixels() == d.Work.Bottom - d.Work.Top && scroll.ScrollableHeight > 0 && thumb.Opacity == 1 &&
                   ReferenceEquals(editor.Document, longDocument),
                "resizing 82,000 characters preserves the document and keeps scrolling within one screen");
            font.Value = 100;
            Settle();
            editor.ScrollToEnd();
            Settle();
            Assert(scroll.VerticalOffset > 0, "the overflowing editor can scroll down its document");
            // Materialize the final line before comparing a real scrolled HWND.
            var lastLine = run.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            double LastLineY() => editor.PointToScreen(lastLine.GetCharacterRect(LogicalDirection.Backward).Location).Y;
            _ = LastLineY();
            editor.ScrollToEnd();
            Settle();
            var endY = LastLineY();
            var endOffset = scroll.VerticalOffset;
            var endViewport = editor.ViewportHeight;
            foreach (var mode in new[] { "FinishEditing", "BeginEditing", "FinishEditing" })
            {
                Invoke(note, mode);
                DrainFormatting();
                var chrome = (NoteChrome)note.Content;
                var slide = Slide(chrome);
                if (slide != null)
                {
                    foreach (var t in new[] { 0, .5, .999 })
                    {
                        Sample(chrome, slide, t);
                        if (Math.Abs(LastLineY() - endY) > .1 || scroll.VerticalOffset != endOffset)
                            throw new Exception($"Scrolled {mode} frame {t}: glyph {endY} to {LastLineY()}, offset {endOffset} to {scroll.VerticalOffset}.");
                    }
                    EndSlide(chrome, slide);
                }
                Settle();
                Assert(Math.Abs(LastLineY() - endY) < .1 && scroll.VerticalOffset == endOffset && editor.ViewportHeight == endViewport,
                    $"a screen-full note keeps its last line at screen Y={endY:F1} and the exact same scroll offset through {mode}");
            }
            Assert(Pixels() == d.Work.Bottom - d.Work.Top - 2 * d.BarPixels && thumb.Opacity == 0 && !thumb.IsHitTestVisible,
                "a screen-height reading note retracts its two edges and hides its scrollbar");
            run.Text = "短";
            Settle();
            Fits("shortening the screen-height reading note removes the empty area");
            var fitted = DesktopIntegration.GetNoteDisplay(handle);
            Assert(Math.Abs(note.Top + fitted.BarPixels / fitted.Scale - Math.Min(anchor, (fitted.Work.Bottom - fitted.BarPixels - shortHeight) / fitted.Scale)) < 1 && Pixels() == shortHeight,
                "after shrinking, the short note returns to its chosen position");

            // Measure the native rectangle and the glyph from before the first frame
            // through completion at each screen edge.
            d = DesktopIntegration.GetNoteDisplay(handle);
            note.Top += (d.Work.Bottom - editHeight - 2 - d.Bounds.Top) / d.Scale;
            Settle();
            var p = run.ContentStart;
            double TextOnScreen() => editor.PointToScreen(p.GetCharacterRect(LogicalDirection.Forward).Location).Y;
            if (SystemParameters.ClientAreaAnimation)
            {
                var chrome = (NoteChrome)note.Content;
                foreach (var position in new[] { "bottom", "top", "middle" })
                {
                    d = DesktopIntegration.GetNoteDisplay(handle);
                    var wanted = position == "top" ? d.Work.Top : position == "bottom" ? d.Work.Bottom - editHeight : (d.Work.Top + d.Work.Bottom) / 2;
                    note.Top += (wanted - d.Bounds.Top) / d.Scale;
                    Settle();
                    var reading = DesktopIntegration.GetNoteDisplay(handle).Bounds;
                    var readY = TextOnScreen();
                    foreach (var mode in new[] { "BeginEditing", "FinishEditing" })
                    {
                        Invoke(note, mode);
                        DrainFormatting();
                        var slide = Slide(chrome);
                        foreach (var time in new[] { 0, .25, .5, .8, .995 })
                        {
                            Sample(chrome, slide, time);
                            if (Math.Abs(TextOnScreen() - readY) > .1) throw new Exception($"{position} {mode} frame {time}: glyph {readY} to {TextOnScreen()}");
                        }
                        EndSlide(chrome, slide);
                        var b = DesktopIntegration.GetNoteDisplay(handle).Bounds;
                        Assert(Math.Abs(TextOnScreen() - readY) < .1 && b.Equals(reading) &&
                               b.Top >= d.Work.Top && b.Bottom <= d.Work.Bottom,
                            $"{position} {mode}: the native window and the glyph stay fixed through the final frame");
                    }
                }
                Invoke(note, "BeginEditing");
                DrainFormatting();
                Sample(chrome, Slide(chrome), .6);
                Invoke(note, "FinishEditing");
                DrainFormatting();
                Sample(chrome, Slide(chrome), .25);
            }
            note.Close();
            note.Open(activate:false);
            Assert(Pixels() == shortHeight && !((NoteChrome)note.Content).BarsVisible,
                "hiding during a partially reversed slide reopens directly as a compact reading note");
            Settle();
            Fits("a previously hidden note reopens at the height of its current content");

            Invoke(note, "BeginEditing");
            Settle();
            void PasteLines(int count)
            {
                editor.SelectAll();
                var markdown = string.Join("\n", Enumerable.Repeat("**测量行**", count));
                var clip = new DataObject(DataFormats.UnicodeText, markdown);
                var paste = new DataObjectPastingEventArgs(clip, false, DataFormats.UnicodeText);
                editor.RaiseEvent(paste);
                if (!paste.CommandCancelled) throw new Exception("The formatted paste did not reach the editor.");
                Settle();
            }
            var lineHeight = Math.Max(run.ContentStart.GetCharacterRect(LogicalDirection.Forward).Height, MarkdownView.BodyLineHeight);
            var rows = (int)Math.Floor((d.AvailablePaperHeight - 24) / lineHeight);
            PasteLines(rows);
            Fits("a formatted Markdown paste just under one screen remains fully visible");
            Assert(d.Work.Bottom - d.Work.Top - Pixels() < 2 * lineHeight * d.Scale,
                "the fitting case exercises the boundary within two text lines of a full screen");
            PasteLines(rows + 2);
            Assert(Pixels() == d.Work.Bottom - d.Work.Top && thumb.Opacity == 1 && scroll.ScrollableHeight > 0,
                "two more pasted lines cross the screen limit and enable scrolling");
            editor.Undo();
            Settle();
            Fits("undoing the overflowing paste restores the fitted height and hides the scrollbar");

            var fresh = new Window2(new NoteData());
            try
            {
                var center = new DesktopIntegration.Point { X = (d.Work.Left + d.Work.Right) / 2, Y = (d.Work.Top + d.Work.Bottom) / 2 };
                Invoke(fresh, "BeginEditing");
                DesktopIntegration.PlaceAtPoint(fresh, center);
                fresh.Open(edit:true, activate:false);
                Settle();
                var positioned = DesktopIntegration.GetNoteDisplay(new WindowInteropHelper(fresh).Handle);
                var b = positioned.Bounds;
                Assert(Math.Abs(b.Top + b.Bottom - 2 * center.Y) <= 1 && Math.Abs(b.Left + b.Right - 2 * center.X) <= 1 &&
                       b.Bottom - b.Top == (int)Math.Ceiling(160 * positioned.Scale) + 2 * positioned.BarPixels,
                    $"a new empty editing note centers its body and both external bars on the requested point (height={b.Bottom - b.Top}px)");
            }
            finally { fresh.DisposeWindow(); }

            TestAdjustableHeight(library, store, Settle);
            TestFoldedHeight(Settle);
        }
        finally
        {
            library.PrepareForShutdown();
            note.DisposeWindow();
            library.Close();
            settingsDirectory.Delete(true);
        }
    }

    private static void TestAdjustableHeight(MainWindow library, NoteStore store, Action settle)
    {
        var data = new NoteData { Markdown = "已有文字", Left = 190, Top = 100 };
        var note = (Window2)Invoke(library, "AddNote", data);
        try
        {
            note.Open(activate:false);
            settle();
            var handle = new WindowInteropHelper(note).Handle;
            DesktopIntegration.NoteDisplay Display() => DesktopIntegration.GetNoteDisplay(handle);
            int Height() => Display().Bounds.Bottom - Display().Bounds.Top;
            var display = Display();
            int Hit(int x, int y) => SendMessage(handle, 0x0084, IntPtr.Zero,
                new IntPtr(((long)(ushort)y << 16) | (ushort)x)).ToInt32();
            void Resize(int edge, int height) => DragNoteHeight(handle, edge, height, settle);

            var center = (display.Bounds.Left + display.Bounds.Right) / 2;
            var inset = (int)Math.Ceiling(2 * display.Scale);
            Assert(Hit(center, display.Bounds.Top + display.BarPixels + inset) == 12 &&
                   Hit(center, display.Bounds.Bottom - display.BarPixels - inset) == 15 &&
                   Hit(display.Bounds.Left + inset, (display.Bounds.Top + display.Bounds.Bottom) / 2) == 10 &&
                   Hit(center, display.Bounds.Top + inset) == -1,
                "the visible reading edges resize and the clear toolbar strip remains click-through");
            var taller = display.WindowHeight(240);
            Resize(6, taller);
            Assert(Height() == taller && Display().Bounds.Top == display.Bounds.Top && data.ManualMinimumHeight == display.PaperHeight(taller),
                "dragging the bottom edge reserves blank space and keeps the top fixed");
            var bottom = Display().Bounds.Bottom;
            var reserved = display.WindowHeight(210);
            Resize(3, reserved);
            Assert(Height() == reserved && Display().Bounds.Bottom == bottom && data.ManualMinimumHeight == display.PaperHeight(reserved),
                "dragging the top edge shortens the reserved height and keeps the bottom fixed");

            var editor = Find<RichTextBox>(note);
            var scroller = Find<ScrollViewer>(editor);
            var thumb = (ScrollBar)scroller.Template.FindName("PART_VerticalScrollBar", scroller);
            var chrome = (NoteChrome)note.Content;
            var limited = display with { HeightLimitPercent = 25 };
            var row = (Paragraph)editor.Document.Blocks.FirstBlock;
            var lineHeight = Math.Max(row.ContentStart.GetCharacterRect(LogicalDirection.Forward).Height, MarkdownView.BodyLineHeight);
            int lines = (int)Math.Ceiling((Math.Max(limited.AvailablePaperHeight, display.PaperHeight(reserved)) + 35) / lineHeight);
            var added = new Span();
            for (int i = 0; i < lines; i++) { added.Inlines.Add(new LineBreak()); added.Inlines.Add(new Run("追加一行")); }
            row.Inlines.Add(added);
            settle();
            var fitsAll = Height();
            Invoke(note, "BeginEditing");
            settle();
            Assert(fitsAll > reserved && Height() == fitsAll && scroller.ScrollableHeight < .02 && thumb.Opacity == 0 &&
                   Hit(center, Display().Bounds.Top + inset) == 12 && Hit(center, Display().Bounds.Bottom - inset) == 15,
                "typing grows beyond the reserved height, and editing shows every line with both edges resizable");
            var slider = (Slider)library.FindName("HeightLimitSlider");
            slider.Value = 25;
            settle();
            Assert(Height() == limited.MaximumWindowHeight && scroller.ScrollableHeight > 0 && thumb.Opacity == 1 &&
                   store.LoadSettings().NoteHeightLimitPercent == 25 && data.ManualMinimumHeight == display.PaperHeight(reserved),
                "the saved slider cap includes both editing bars and shows a scrollbar only for overflow");
            Invoke(note, "FinishEditing");
            settle();
            Assert(Height() == limited.MaximumWindowHeight && Math.Abs(chrome.SurfaceBounds.Height - limited.AvailablePaperHeight) < .01 &&
                   scroller.ScrollableHeight > 0 && thumb.Opacity == 0,
                "reading uses the same capped viewport and keeps the scrollbar hidden");

            slider.Value = 100;
            settle();
            Resize(6, 1);
            var minimum = Height();
            Assert(minimum < display.WindowHeight(0) && editor.ViewportHeight >= 2 * lineHeight - .02 &&
                   data.CompactHeight == display.PaperHeight(minimum) && data.ManualMinimumHeight == null &&
                   editor.IsReadOnly && scroller.ScrollableHeight > 0 && thumb.Opacity == 0,
                $"a reading note can shrink to two lines and keeps the rest scrollable (viewport={editor.ViewportHeight:F2}, line={lineHeight:F2})");
            var clickOnCompact = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = row.Inlines.OfType<Run>().First() };
            var compactSurfaceHeight = chrome.SurfaceBounds.Height;
            var expandSizeFlashed = false;
            void WatchExpandResize(object sender, SizeChangedEventArgs e)
            {
                if (chrome.SurfaceBounds.Height > compactSurfaceHeight + 2) expandSizeFlashed = true;
            }
            chrome.SizeChanged += WatchExpandResize;
            try { editor.RaiseEvent(clickOnCompact); }
            finally { chrome.SizeChanged -= WatchExpandResize; }
            if (SystemParameters.ClientAreaAnimation)
            {
                Assert(!expandSizeFlashed, "resizing the host HWND before frame 0 never flashes the unclipped full height");
                var expandSlide = Slide(chrome);
                Assert(expandSlide != null && chrome.IsHeightAnimating,
                    "clicking a compact long note launches a smooth sheet expansion transition");
                Sample(chrome, expandSlide, 0);
                var frame0Height = chrome.SurfaceBounds.Height;
                Sample(chrome, expandSlide, .5);
                var midHeight = chrome.SurfaceBounds.Height;
                Assert(Math.Abs(frame0Height - compactSurfaceHeight) < 2 && midHeight > frame0Height &&
                       midHeight < fitsAll / display.Scale,
                    $"compact expansion interpolates smoothly from reading to full height ({frame0Height:F1} -> {midHeight:F1} -> {fitsAll / display.Scale:F1})");
                EndSlide(chrome, expandSlide);
            }
            settle();
            Assert(clickOnCompact.Handled && Height() == fitsAll && scroller.ScrollableHeight < .02 &&
                   chrome.BarsVisible && editor.Selection.IsEmpty && !chrome.IsHeightAnimating,
                "clicking a compact note expands it smoothly without starting a drag-selection across moved text");

            if (SystemParameters.ClientAreaAnimation)
            {
                Invoke(note, "FinishEditing");
                var collapseSlide = Slide(chrome);
                Assert(collapseSlide != null && chrome.IsHeightAnimating && Height() == fitsAll,
                    "leaving a compact long note animates contraction before shrinking the native window");
                Sample(chrome, collapseSlide, .4);
                var midCollapse = chrome.SurfaceBounds.Height;
                Assert(midCollapse < fitsAll / display.Scale && midCollapse > compactSurfaceHeight,
                    $"compact collapse smoothly contracts the sheet ({midCollapse:F1})");
                // Re-entering editing mid-collapse reverses smoothly back to full height.
                Invoke(note, "BeginEditing");
                var reverseSlide = Slide(chrome);
                Assert(reverseSlide != null && chrome.IsHeightAnimating,
                    "re-entering editing mid-collapse reverses smoothly back into expansion");
                Sample(chrome, reverseSlide, 0);
                Assert(Math.Abs(chrome.SurfaceBounds.Height - midCollapse) < 2,
                    "reversal starts from the live mid-collapse height without jumping");
                EndSlide(chrome, reverseSlide);
                settle();
                Assert(Height() == fitsAll && !editor.IsReadOnly && chrome.BarsVisible,
                    "completing the reversal restores the full editing note cleanly");

                // Verify completing a collapse shrinks the HWND without flashing full height.
                Invoke(note, "FinishEditing");
                var fullCollapseSlide = Slide(chrome);
                var collapseFlashed = false;
                void WatchCollapseResize(object sender, SizeChangedEventArgs e)
                {
                    if (chrome.SurfaceBounds.Height > compactSurfaceHeight + 2) collapseFlashed = true;
                }
                chrome.SizeChanged += WatchCollapseResize;
                try
                {
                    Sample(chrome, fullCollapseSlide, .999);
                    EndSlide(chrome, fullCollapseSlide);
                }
                finally { chrome.SizeChanged -= WatchCollapseResize; }
                settle();
                Assert(!collapseFlashed && Height() == minimum && Math.Abs(chrome.SurfaceBounds.Height - compactSurfaceHeight) < 2,
                    "finishing a compact collapse commits the compact HWND without flashing full height");

                // Return to expanded editing state for the remaining assertions below.
                Invoke(note, "BeginEditing");
                settle();
            }

            slider.Value = 25;
            settle();
            var document = editor.Document;
            editor.CaretPosition = row.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            var caret = editor.CaretPosition;
            var compact = display.WindowHeight(4 * lineHeight + 24, minimumPaperHeight: 0);
            Resize(6, compact);
            var caretRect = editor.CaretPosition.GetCharacterRect(editor.CaretPosition.LogicalDirection);
            Assert(Height() == compact && data.CompactHeight == display.PaperHeight(compact) && ReferenceEquals(editor.Document, document) &&
                   editor.CaretPosition.CompareTo(caret) == 0 && !editor.IsReadOnly && chrome.BarsVisible &&
                   caretRect.Bottom <= editor.ViewportHeight + .02 && caretRect.Top >= -.02 && thumb.Opacity == 0,
                $"shrinking an overflowing editor preserves its caret and toolbar below the scrollbar threshold (caret={caretRect}, viewport={editor.ViewportHeight:F2})");

            var appended = editor.CaretPosition.InsertLineBreak();
            appended.InsertTextInRun("继续写");
            editor.CaretPosition = row.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            settle();
            Assert(Math.Abs(Height() - compact - lineHeight * display.Scale) <= 1.01 && !editor.IsReadOnly &&
                   data.Markdown.EndsWith("继续写", StringComparison.Ordinal) && thumb.Opacity == 0,
                $"writing another line grows by that line only (growth={Height() - compact}px, line={lineHeight * display.Scale:F2}px)");

            Invoke(note, "FinishEditing");
            settle();
            Assert(Height() == compact && editor.IsReadOnly, "leaving the editor returns to the height chosen during editing");
            Invoke(library, "Save");
            var saved = store.Load().Single(item => item.Id == data.Id);
            note.Close();
            note.Open(activate:false);
            Assert(Height() == compact && saved.CompactHeight == data.CompactHeight && saved.Height == data.CompactHeight,
                "the reading height survives storage and reopening independently of the edited height");
            slider.Value = 100;
            Invoke(note, "BeginEditing");
            settle();
            Assert(Height() > fitsAll && scroller.ScrollableHeight < .02 && thumb.Opacity == 0,
                "a new editing session expands to show all the text including the added line");
            Invoke(note, "FinishEditing");
            settle();
            var reset = chrome.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "恢复自动高度"));
            reset.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            settle();
            Assert(Height() > fitsAll && data.CompactHeight == null && scroller.ScrollableHeight < .02,
                "the context menu clears the compact height and fits the text again");

            // When a previously shortened note loses text so content fits within CompactHeight,
            // entering and leaving editing must stay at the exact same fitted height without jumping.
            data.CompactHeight = 280;
            row.Inlines.Clear();
            row.Inlines.Add(new Run("删短后的内容"));
            settle();
            var settledReading = Height();
            Invoke(note, "BeginEditing");
            settle();
            var settledEditing = Height();
            Invoke(note, "FinishEditing");
            settle();
            Assert(settledReading == settledEditing && Height() == settledReading && settledReading < display.WindowHeight(280),
                $"a stale CompactHeight larger than content keeps reading and editing heights identical without jumping (reading={settledReading}, editing={settledEditing}, after={Height()})");
        }
        finally { note.DisposeWindow(); }
    }

    private static void TestFoldedHeight(Action settle)
    {
        const string shortMarkdown = "# 标题\n\n正文";
        var shortNote = new Window2(new NoteData { Markdown = shortMarkdown });
        var other = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 220, Height = 100 };
        try
        {
            shortNote.Open(edit: true, activate: false);
            var handle = new WindowInteropHelper(shortNote).Handle;
            SetActiveWindow(handle);
            other.Show();
            SetActiveWindow(new WindowInteropHelper(other).Handle);
            settle();
            var editor = Find<NoteEditor>(shortNote);
            Assert(!shortNote.IsActive && editor.IsReadOnly, "leaving an active editor returns the note to reading mode");
            var originalViewport = editor.ViewportHeight;
            var arrows = (Canvas)typeof(Window2).GetField("headingArrows", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(shortNote);
            void ClickArrow()
            {
                ((Button)arrows.Children[0]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                settle();
            }

            const int clientLeftButtonDown = (0x0201 << 16) | 1;
            SendMessage(handle, 0x0021, handle, new IntPtr(clientLeftButtonDown)); // WM_MOUSEACTIVATE
            SetActiveWindow(handle);
            settle();
            ClickArrow();
            var foldedViewport = editor.ViewportHeight;
            Assert(shortNote.IsActive && editor.IsReadOnly && shortNote.Data.Markdown == shortMarkdown,
                "a mouse-activated heading arrow folds in reading mode and preserves the saved text");
            Assert(foldedViewport < originalViewport && editor.ExtentHeight <= foldedViewport + .02,
                "a short automatic note contracts to its visible heading");
            ClickArrow();
            Assert(editor.IsReadOnly && editor.ViewportHeight == originalViewport, "unfolding in reading mode restores the original height");
            ClickArrow();
            var title = ((Paragraph)editor.Document.Blocks.FirstBlock).Inlines.OfType<Run>().First();
            editor.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = title });
            settle();
            Assert(editor.ViewportHeight == foldedViewport && !editor.IsReadOnly,
                "clicking note text still enters editing and keeps the folded paper height");
            ClickArrow();
            Assert(editor.ViewportHeight == originalViewport && !editor.IsReadOnly,
                "unfolding in editing mode restores the original automatic height");
        }
        finally
        {
            other.Close();
            shortNote.DisposeWindow();
        }

        var markdown = "# 上节\n\n" + string.Join("\n\n", Enumerable.Repeat("正文", 15)) + "\n\n# 下节\n\n正文\n\n结尾";
        var data = new NoteData { Markdown = markdown, CompactHeight = 280 };
        var note = new Window2(data);
        try
        {
            note.SetTextScale(new ScaleTransform(1.2, 1.2));
            note.Open(activate: false);
            settle();
            var editor = Find<NoteEditor>(note);
            var heading = (Paragraph)editor.Document.Blocks.FirstBlock;
            var readingViewport = editor.ViewportHeight;
            editor.ToggleHeadingFold(heading);
            settle();
            Assert(editor.ViewportHeight < readingViewport && editor.ExtentHeight <= editor.ViewportHeight + .02 && data.CompactHeight == 280,
                "folding reduces unused space in compact reading without overwriting the dragged height");
            editor.ToggleHeadingFold(heading);
            settle();
            Assert(editor.ViewportHeight == readingViewport, "unfolding in reading restores the saved compact viewport");

            Invoke(note, "BeginEditing");
            settle();
            var handle = new WindowInteropHelper(note).Handle;
            var display = DesktopIntegration.GetNoteDisplay(handle);
            int Height()
            {
                var bounds = DesktopIntegration.GetNoteDisplay(handle).Bounds;
                return bounds.Bottom - bounds.Top;
            }
            var compact = display.WindowHeight(105, minimumPaperHeight: 0);
            DragNoteHeight(handle, 6, compact, settle);
            editor.ToggleHeadingFold(heading);
            settle();
            var extentBefore = editor.ExtentHeight;
            var heightBefore = Height();
            var row = (Paragraph)editor.Document.Blocks.LastBlock;
            row.Inlines.Add(new LineBreak());
            row.Inlines.Add(new Run("续写"));
            settle();
            var growth = Height() - heightBefore;
            Assert(heightBefore == compact && growth > 0 && Math.Abs(growth - (editor.ExtentHeight - extentBefore) * 1.2 * display.Scale) <= 1.01,
                $"typing after folding still grows a manually shortened editor at 120 percent scale (heightBefore={heightBefore}, compact={compact}, growth={growth}, extentBefore={extentBefore:F2}, extentAfter={editor.ExtentHeight:F2}, scale={display.Scale:F2})");
            var editedHeight = Height();
            editor.ToggleHeadingFold(heading);
            settle();
            Assert(Height() == editedHeight && data.CompactHeight == display.PaperHeight(compact),
                "unfolding preserves the growth from new text and the original reading preference");
        }
        finally { note.DisposeWindow(); }
    }

    private static void DragNoteHeight(IntPtr handle, int edge, int height, Action settle)
    {
        var bounds = DesktopIntegration.GetNoteDisplay(handle).Bounds;
        if (edge == 3) bounds.Top = bounds.Bottom - height;
        else bounds.Bottom = bounds.Top + height;
        var proposed = Marshal.AllocHGlobal(Marshal.SizeOf<DesktopIntegration.Rect>());
        try
        {
            Marshal.StructureToPtr(bounds, proposed, false);
            SendMessage(handle, 0x0214, new IntPtr(edge), proposed);
            DesktopIntegration.SetNoteBounds(handle, Marshal.PtrToStructure<DesktopIntegration.Rect>(proposed));
            SendMessage(handle, 0x0232, IntPtr.Zero, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(proposed); }
        settle();
    }
}
