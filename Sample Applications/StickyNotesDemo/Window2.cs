using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shell;
using System.Windows.Threading;
using static StickyNotesDemo.MarkdownView;

namespace StickyNotesDemo;

public sealed class Window2 : Window
{
    private const double FormatButtonWidth = 32;
    private const double ResizeBorder = 5;
    private const double HeadingArrowWidth = 14;
    private const double HeadingArrowHeight = 20;
    private const double FoldBadgeWidth = 24;
    private const double FoldBadgeHeight = 16;
    private static readonly Brush HeaderIconForeground = CreateFrozenBrush(Color.FromRgb(78, 78, 78));
    private static readonly Brush FoldArrowFill = CreateFrozenBrush(Color.FromArgb(115, 0, 0, 0));
    private static readonly Brush FoldBadgeBackground = CreateFrozenBrush(Color.FromArgb(20, 0, 0, 0));
    private static readonly Brush FoldBadgeForeground = CreateFrozenBrush(Color.FromArgb(145, 0, 0, 0));

    private static SolidColorBrush CreateFrozenBrush(Color color) { var b = new SolidColorBrush(color); b.Freeze(); return b; }
    private static readonly ResourceDictionary FormattingToolbarStyles = new()
    {
        Source = new Uri("pack://application:,,,/Stick It;component/Assets/FormattingToolbar.xaml")
    };

    public NoteData Data { get; }
    public event Action Changed;
    internal event Action CardChanged;
    public event Action DeleteRequested;
    internal event Action NewNoteRequested;
    internal event Action<int> FontZoomRequested;
    private readonly NoteEditor editor;
    private readonly Grid body = new();
    private readonly Canvas headingArrows = new();
    private readonly Canvas foldBadges = new();
    private readonly Border paper;
    private readonly NoteChrome chrome;
    private readonly ScrollViewer footer;
    private readonly TextBlock placeholder;
    private readonly ContextMenu editContext;
    private DispatcherOperation formattingRefresh;
    private DispatcherOperation heightFit;
    private DispatcherOperation pinRepair;
    private bool fittingHeight;
    private bool draggingNote;
    private int? heightBeforeVerticalResize;
    private (double ContentAtResize, double LastContent, FoldedSection[] Folds)? compactEditHeight;
    private DesktopIntegration.Rect? animatingTargetBounds;
    private bool animateNextFit;
    private FoldedSection[] lastFittedFolds = [];
    private bool disposing;
    private bool editing;
    private bool headingArrowsDirty = true;
    private bool resumeEditingOnActivation;
    private int readingWheelDelta;
    internal bool MousePassthrough { get; private set; }
    internal int HeightLimitPercent { get; private set; } = NoteSettings.MaxNoteHeightPercent;

    public Window2(NoteData data)
    {
        Data=data;
        Title="Stick It";
        Icon=BitmapFrame.Create(new Uri("pack://application:,,,/Stick It;component/Assets/StickIt.ico"));
        Width=data.Width; Height=data.Height; Left=data.Left; Top=data.Top;
        MinWidth=200; Topmost=true; ShowInTaskbar=false;
        WindowStyle=WindowStyle.None; ResizeMode=ResizeMode.CanResize;
        Background=Brushes.Transparent; AllowsTransparency=true;
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight=0, ResizeBorderThickness=new Thickness(ResizeBorder,0,ResizeBorder,0), GlassFrameThickness=new Thickness(0), CornerRadius=new CornerRadius(NoteChrome.Corner) });
        paper=new Border { Background=Brushes.Transparent, Padding=new Thickness(20,12,6,12) };
        paper.MouseLeftButtonDown += (_, e) => {
            if (e.ButtonState==MouseButtonState.Pressed && e.OriginalSource==paper) DragMove();
        };
        var header=new Grid { Background=Brushes.Transparent, Margin=new Thickness(10,0,8,0) };
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState==MouseButtonState.Pressed) DragMove(); };

        var context = CreateNoteContextMenu();
        editContext = CreateEditContextMenu();

        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var addButton = IconButton("\uE710", "新建便签");
        addButton.Click += (_, _) => NewNoteRequested?.Invoke();
        var moreButton = IconButton("\uE712", "颜色与更多选项");
        moreButton.Click += (_, _) =>
        {
            context.PlacementTarget = moreButton;
            context.Placement = PlacementMode.Bottom;
            context.IsOpen = true;
        };
        leftActions.Children.Add(addButton);
        leftActions.Children.Add(moreButton);
        header.Children.Add(leftActions);

        var close = IconButton("\uE8BB", "收起便签");
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Click += (_, _) => Close();
        header.Children.Add(close);

        editor = new NoteEditor(data.Markdown) { ContextMenu = context };
        if (data.FoldedHeadings is { Length: > 0 })
            editor.RestoreFoldedHeadings(data.FoldedHeadings);
        body.Children.Add(editor);
        footer = CreateFormattingToolbar();
        paper.Child = new Grid { Children = { body, headingArrows, foldBadges } };
        chrome = new NoteChrome(paper, header, footer) { Background = PaperBrush, ContextMenu = context };
        Content = chrome;
        editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.ExtentHeightChange != 0) QueueHeightFit();
        }));
        placeholder=new TextBlock
        {
            Text="写点什么…", FontFamily=BodyFont, FontSize=BodyFontSize, Foreground=BodyForeground,
            Opacity=.38, IsHitTestVisible=false, Margin=new Thickness(0,1,0,0)
        };
        body.Children.Add(placeholder);
        UpdatePlaceholder();
        editor.DocumentEdited += () =>
        {
            headingArrowsDirty = true;
            SaveDocumentChanges();
            QueueFormattingRefresh();
        };
        editor.ExitEditRequested += () => { if (editing) FinishEditing(); };
        headingArrows.LayoutUpdated += (_, _) => LayoutHeadingArrows();
        editor.SelectionChanged += (_, _) => QueueFormattingRefresh();
        editor.GotKeyboardFocus += (_, _) => QueueFormattingRefresh();
        // Navigation can clear typing marks after SelectionChanged, even if
        // the caret is already at the beginning or end of the document.
        editor.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, _) => QueueFormattingRefresh()), true);
        editor.PreviewMouseLeftButtonDown += (_, e) => {
            if (!editing)
            {
                for (var node=e.OriginalSource as DependencyObject; node!=null;)
                {
                    if (node is Hyperlink or CheckBox) return;
                    node=node is FrameworkContentElement content ? content.Parent :
                        node is Visual ? VisualTreeHelper.GetParent(node) : null;
                }
                if (Data.Markdown.Length != 0 && e.OriginalSource is not FrameworkContentElement &&
                    e.GetPosition(paper).Y < NoteChrome.BarHeight && editor.GetPositionFromPoint(e.GetPosition(editor), false) == null)
                {
                    e.Handled = true;
                    DragMove();
                    return;
                }
                var clicked = editor.GetPositionFromPoint(e.GetPosition(editor), true);
                if (SetEditing(true))
                {
                    if (clicked != null) editor.CaretPosition = clicked;
                    else editor.Selection.Select(editor.CaretPosition, editor.CaretPosition);
                    editor.Focus();
                    e.Handled = true;
                }
            }
            QueueFormattingRefresh();
        };
        editor.AddHandler(Hyperlink.RequestNavigateEvent, new RequestNavigateEventHandler(OpenLink));
        Deactivated += (_, _) =>
        {
            var wasEditing = editing;
            if (!context.IsOpen && !editContext.IsOpen) FinishEditing();
            resumeEditingOnActivation = wasEditing;
        };
        Activated += (_, _) =>
        {
            // The native window can reactivate with its previous keyboard focus
            // after an input-language popup or switching applications, without a click.
            if (resumeEditingOnActivation) BeginEditing();
        };
        void HandleContextClosed(object sender, RoutedEventArgs e)
        {
            if (editing && IsActive) editor.Focus();
            else FinishEditing();
        }
        context.Closed += HandleContextClosed;
        editContext.Closed += HandleContextClosed;
        LocationChanged += (_, _) =>
        {
            if (fittingHeight || WindowState != WindowState.Normal) return;
            Data.Left = Left;
            Data.Top = Top + chrome.SlotHeight;
            Changed?.Invoke();
            QueueHeightFit();
        };
        SizeChanged += (_, e) =>
        {
            if (WindowState != WindowState.Normal) return;
            if (e.WidthChanged) { Data.Width = e.NewSize.Width; Changed?.Invoke(); }
            QueueHeightFit();
        };
        DpiChanged += (_, _) => QueueHeightFit();
        StateChanged += (_, _) => QueueHeightFit();
    }
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        DesktopIntegration.ConfigureNoteWindow(handle);
        HwndSource.FromHwnd(handle).AddHook(NoteWindowMessage);
        if (MousePassthrough)
            DesktopIntegration.SetNoteMousePassthrough(new WindowInteropHelper(this).Handle, true);
    }

    private IntPtr NoteWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Let the click choose whether to edit instead of resuming before it arrives.
        if (message == 0x0021) resumeEditingOnActivation = false; // WM_MOUSEACTIVATE
        if (message == 0x0047 && IsVisible && !disposing && pinRepair == null && !DesktopIntegration.IsTopmost(hwnd)) // WM_WINDOWPOSCHANGED
        {
            // WPF updates WindowState after this message during a native restore.
            pinRepair = Dispatcher.InvokeAsync(() =>
            {
                pinRepair = null;
                if (IsVisible && !disposing && WindowState != WindowState.Minimized)
                    DesktopIntegration.EnsureNoteTopmost(hwnd);
            });
        }
        if (message == 0x0216) // WM_MOVING: allow crossing a monitor edge.
        {
            CompleteHeightTransition();
            draggingNote = true;
        }
        if (message == 0x0214 && wParam.ToInt32() >= 3) // WM_SIZING, WMSZ_TOP through WMSZ_BOTTOMRIGHT.
        {
            CompleteHeightTransition();
            LimitVerticalResize(hwnd, wParam.ToInt32() < 6, lParam);
            handled = true;
            return new IntPtr(1);
        }
        if (message == 0x0232) // WM_EXITSIZEMOVE.
        {
            draggingNote = false;
            SaveVerticalResize(hwnd);
        }
        if (message is 0x0232 or 0x007E or 0x001A) QueueHeightFit(); // Move/resize finished, display or work area changed.
        if (message == 0x0084) // WM_NCHITTEST.
        {
            var point = DesktopIntegration.PointInWindow(hwnd, lParam);
            if (MousePassthrough || !chrome.ContainsSurface(point))
            {
                handled = true;
                return new IntPtr(-1); // HTTRANSPARENT.
            }

            // In reading mode the visible edges sit inside the native window.
            var surface = chrome.SurfaceBounds;
            var edge = point.Y < surface.Top + ResizeBorder ? 12 : point.Y >= surface.Bottom - ResizeBorder ? 15 : 0;
            if (edge != 0 && WindowState == WindowState.Normal)
            {
                // HTTOP/HTBOTTOM are immediately followed by their left and right corners.
                if (point.X < ResizeBorder) edge += 1;
                else if (point.X >= surface.Right - ResizeBorder) edge += 2;
                handled = true;
                return new IntPtr(edge);
            }
        }
        // Scroll a hovered reading note without activating its window or
        // moving keyboard focus into the editor.
        if (message == 0x020A && !editing && !MousePassthrough && chrome.ContainsSurface(DesktopIntegration.PointInWindow(hwnd, lParam)))
        {
            ScrollReadingContent(unchecked((short)(wParam.ToInt64() >> 16)));
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void LimitVerticalResize(IntPtr hwnd, bool fromTop, IntPtr proposedBounds)
    {
        var display = DesktopIntegration.GetNoteDisplay(hwnd, HeightLimitPercent);
        heightBeforeVerticalResize ??= display.Bounds.Bottom - display.Bounds.Top;
        var bounds = Marshal.PtrToStructure<DesktopIntegration.Rect>(proposedBounds);
        var minimum = display.WindowHeight(0, minimumPaperHeight: MinimumDraggedPaperHeight);
        var room = fromTop ? bounds.Bottom - display.Work.Top : display.Work.Bottom - bounds.Top;
        var maximum = Math.Max(minimum, Math.Min(display.MaximumWindowHeight, room));
        var height = Math.Clamp(bounds.Bottom - bounds.Top, minimum, maximum);
        if (fromTop) bounds.Top = bounds.Bottom - height;
        else bounds.Bottom = bounds.Top + height;
        Marshal.StructureToPtr(bounds, proposedBounds, false);
        editor.SetValue(NoteEditor.HideOverflowScrollbarProperty, height < display.MaximumWindowHeight);
    }

    private void SaveVerticalResize(IntPtr hwnd)
    {
        if (heightBeforeVerticalResize is not int startHeight) return;
        // A corner drag may also have rewrapped the document.
        UpdateLayout();
        heightBeforeVerticalResize = null;
        var display = DesktopIntegration.GetNoteDisplay(hwnd, HeightLimitPercent);
        var height = display.Bounds.Bottom - display.Bounds.Top;
        if (height == startHeight) return;
        var contentHeight = ContentPaperHeight;
        var paperHeight = display.PaperHeight(height);
        var folds = editor.FoldedSections.ToArray();
        var compact = height < FitVisibleContent(display, contentHeight, folds.Length != 0);
        Data.CompactHeight = compact ? paperHeight : null;
        Data.ManualMinimumHeight = compact ? null : paperHeight;
        compactEditHeight = editing && compact ? (contentHeight, contentHeight, folds) : null;
        Data.Top = Top + display.BarPixels / display.Scale;
        if (editing && compact)
        {
            var caret = editor.CaretPosition.GetCharacterRect(editor.CaretPosition.LogicalDirection);
            if (caret.Top < 0) editor.ScrollToVerticalOffset(editor.VerticalOffset + caret.Top);
            else if (caret.Bottom > editor.ViewportHeight)
                editor.ScrollToVerticalOffset(editor.VerticalOffset + caret.Bottom - editor.ViewportHeight);
        }
        Changed?.Invoke();
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (e.Handled || MousePassthrough) return;
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Delta != 0)
        {
            FontZoomRequested?.Invoke(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }
        if (editing) return;
        ScrollReadingContent(e.Delta);
        e.Handled = true;
    }

    private void ScrollReadingContent(int delta)
    {
        readingWheelDelta += delta;
        var notches = readingWheelDelta / Mouse.MouseWheelDeltaForOneLine;
        readingWheelDelta %= Mouse.MouseWheelDeltaForOneLine;
        var lines = SystemParameters.WheelScrollLines;
        for (var notch = 0; notch < Math.Abs(notches); notch++)
        {
            if (lines < 0)
            {
                if (notches > 0) editor.PageUp(); else editor.PageDown();
            }
            else for (var line = 0; line < lines; line++)
            {
                if (notches > 0) editor.LineUp(); else editor.LineDown();
            }
        }
    }

    internal void SetMousePassthrough(bool enabled)
    {
        if (MousePassthrough == enabled) return;
        if (enabled) FinishEditing();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) DesktopIntegration.SetNoteMousePassthrough(handle, enabled);
        MousePassthrough = enabled;
    }

    public Brush PaperBrush => (Brush)new BrushConverter().ConvertFromString(Data.Color);
    public string PlainText => editor.PlainText;
    internal FlowDocument CreatePreview() => NotePreview.Create(editor.CompleteDocument);

    internal void SetColor(string color)
    {
        if (Data.Color == color) return;
        Data.Color = color;
        chrome.Background = PaperBrush;
        Data.Modified = DateTime.Now;
        NotifyCardChanged();
    }

    private StackPanel CreatePalette(ContextMenu owner)
    {
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4) };
        foreach (var color in NoteData.Colors)
        {
            var swatch = new Button { Width = 24, Height = 24, Margin = new Thickness(3), Background = (Brush)new BrushConverter().ConvertFromString(color), BorderThickness = new Thickness(0), ToolTip = color };
            swatch.Click += (_, _) => { SetColor(color); owner.IsOpen = false; };
            palette.Children.Add(swatch);
        }
        return palette;
    }

    private void ResetManualHeight()
    {
        Data.ManualMinimumHeight = null;
        Data.CompactHeight = null;
        compactEditHeight = null;
        animateNextFit = true;
        QueueHeightFit();
        Changed?.Invoke();
    }

    private ContextMenu CreateNoteContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = CreatePalette(menu), StaysOpenOnClick = true });
        menu.Items.Add(new Separator());
        var resetHeight = new MenuItem { Header = "恢复自动高度" };
        resetHeight.Click += (_, _) => ResetManualHeight();
        menu.Items.Add(resetHeight);
        var delete = new MenuItem { Header = "删除便签" };
        delete.Click += (_, _) => DeleteRequested?.Invoke();
        menu.Items.Add(delete);
        menu.Opened += (_, _) =>
        {
            resetHeight.Visibility = Data.ManualMinimumHeight.HasValue || Data.CompactHeight.HasValue
                ? Visibility.Visible : Visibility.Collapsed;
        };
        return menu;
    }

    private ContextMenu CreateEditContextMenu()
    {
        var menu = new ContextMenu();
        var openLink = new MenuItem { Header = "打开链接" };
        var copyLink = new MenuItem { Header = "复制链接地址" };
        var unlink = new MenuItem { Header = "取消超链接" };
        var linkSeparator = new Separator();
        Hyperlink activeLink = null;
        openLink.Click += (_, _) =>
        {
            if (activeLink?.NavigateUri is { IsAbsoluteUri: true } uri && uri.Scheme is "http" or "https" or "mailto")
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        };
        copyLink.Click += (_, _) =>
        {
            var url = (activeLink?.Tag as LinkInfo)?.Url ?? activeLink?.NavigateUri?.OriginalString;
            if (!string.IsNullOrEmpty(url))
                try { Clipboard.SetText(url); } catch (ExternalException) { }
        };
        unlink.Click += (_, _) => editor.Unlink(activeLink);

        menu.Items.Add(openLink);
        menu.Items.Add(copyLink);
        menu.Items.Add(unlink);
        menu.Items.Add(linkSeparator);

        menu.Items.Add(new MenuItem { Header = "剪切", Command = ApplicationCommands.Cut });
        menu.Items.Add(new MenuItem { Header = "复制", Command = ApplicationCommands.Copy });
        menu.Items.Add(new MenuItem { Header = "粘贴", Command = ApplicationCommands.Paste });
        var pastePlain = new MenuItem { Header = "粘贴为纯文本", InputGestureText = "Ctrl+Shift+V" };
        pastePlain.Click += (_, _) => editor.PastePlainText();
        menu.Items.Add(pastePlain);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = CreatePalette(menu), StaysOpenOnClick = true });
        var resetHeight = new MenuItem { Header = "恢复自动高度" };
        resetHeight.Click += (_, _) => ResetManualHeight();
        menu.Items.Add(resetHeight);
        var delete = new MenuItem { Header = "删除便签" };
        delete.Click += (_, _) => DeleteRequested?.Invoke();
        menu.Items.Add(delete);

        menu.Opened += (_, _) =>
        {
            activeLink = editor.HyperlinkAtPoint(Mouse.GetPosition(editor)) ?? editor.HyperlinkAtCaret();
            var linkVisibility = activeLink != null ? Visibility.Visible : Visibility.Collapsed;
            openLink.Visibility = copyLink.Visibility = unlink.Visibility = linkSeparator.Visibility = linkVisibility;
            resetHeight.Visibility = Data.ManualMinimumHeight.HasValue || Data.CompactHeight.HasValue
                ? Visibility.Visible : Visibility.Collapsed;
        };
        return menu;
    }

    private void ToggleFoldAndSave(Paragraph heading)
    {
        editor.ToggleHeadingFold(heading);
        SyncFoldedHeadings(notifyChanged: true);
        headingArrowsDirty = true;
        headingArrows.InvalidateArrange();
        animateNextFit = true;
        QueueHeightFit();
    }

    private void SyncFoldedHeadings(bool notifyChanged)
    {
        var updated = editor.GetFoldedHeadingIndices();
        var same = (Data.FoldedHeadings == null && updated == null) ||
            (Data.FoldedHeadings != null && updated != null && Data.FoldedHeadings.SequenceEqual(updated));
        if (same) return;
        Data.FoldedHeadings = updated;
        if (notifyChanged) Changed?.Invoke();
    }

    private void LayoutHeadingArrows()
    {
        if (!IsVisible || !editor.IsMeasureValid) return;
        if (headingArrowsDirty)
        {
            headingArrowsDirty = false;
            headingArrows.Children.Clear();
            foldBadges.Children.Clear();
            foreach (var heading in editor.FoldableHeadings)
            {
                var folded = NoteEditor.IsHeadingFolded(heading);
                var button = new Button
                {
                    Content = new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse(folded ? "M0,0 L5,3.5 L0,7 Z" : "M0,0 L7,0 L3.5,5 Z"),
                        Fill = FoldArrowFill
                    },
                    ToolTip = folded ? "展开本节" : "收起本节", Tag = heading,
                    Width = HeadingArrowWidth, Height = HeadingArrowHeight, Focusable = false,
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), Template = FlatButtonTemplate()
                };
                System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
                button.Click += (_, _) => ToggleFoldAndSave(heading);
                Canvas.SetLeft(button, -(HeadingArrowWidth + 1));
                headingArrows.Children.Add(button);

                if (folded)
                {
                    var badge = new Button
                    {
                        Content = new TextBlock
                        {
                            Text = "···", FontSize = 11, FontWeight = FontWeights.Bold,
                            Foreground = FoldBadgeForeground,
                            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
                        },
                        ToolTip = "展开已折叠内容", Tag = heading,
                        Width = FoldBadgeWidth, Height = FoldBadgeHeight, Focusable = false,
                        Background = FoldBadgeBackground,
                        BorderThickness = new Thickness(0), Template = FlatButtonTemplate()
                    };
                    System.Windows.Automation.AutomationProperties.SetName(badge, "展开已折叠内容");
                    badge.Click += (_, _) => ToggleFoldAndSave(heading);
                    foldBadges.Children.Add(badge);
                }
            }
        }

        var viewportHeight = headingArrows.ActualHeight;
        var lastTop = viewportHeight - HeadingArrowHeight;
        foreach (Button button in headingArrows.Children)
        {
            var point = NoteLists.TextStart((Paragraph)button.Tag);
            var bounds = point.HasValidLayout ? point.GetCharacterRect(LogicalDirection.Forward) : Rect.Empty;
            if (bounds.IsEmpty)
            {
                button.Visibility = Visibility.Collapsed;
                continue;
            }
            var center = editor.TranslatePoint(new Point(0, bounds.Top + bounds.Height / 2), headingArrows).Y;
            var visible = center >= 0 && center < viewportHeight && lastTop >= 0;
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) Canvas.SetTop(button, Math.Clamp(center - HeadingArrowHeight / 2, 0, lastTop));
        }

        var maxLeft = Math.Max(0, foldBadges.ActualWidth - FoldBadgeWidth - 4);
        var lastBadgeTop = viewportHeight - FoldBadgeHeight;
        foreach (Button badge in foldBadges.Children)
        {
            var heading = (Paragraph)badge.Tag;
            var endPoint = heading.ContentEnd.GetInsertionPosition(LogicalDirection.Backward) ?? NoteLists.TextStart(heading);
            var bounds = endPoint.HasValidLayout ? endPoint.GetCharacterRect(LogicalDirection.Backward) : Rect.Empty;
            if (bounds.IsEmpty)
            {
                badge.Visibility = Visibility.Collapsed;
                continue;
            }
            var origin = editor.TranslatePoint(new Point(bounds.Right + 6, bounds.Top + bounds.Height / 2), foldBadges);
            var visible = origin.Y >= 0 && origin.Y < viewportHeight && lastBadgeTop >= 0;
            badge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible)
            {
                Canvas.SetLeft(badge, Math.Clamp(origin.X, 0, maxLeft));
                Canvas.SetTop(badge, Math.Clamp(origin.Y - FoldBadgeHeight / 2, 0, lastBadgeTop));
            }
        }
    }

    private void SaveDocumentChanges()
    {
        SyncFoldedHeadings(notifyChanged: false);
        var markdown = editor.Markdown;
        if (Data.Markdown == markdown) return;
        Data.Markdown = markdown;
        Data.Modified = DateTime.Now;
        UpdatePlaceholder();
        NotifyCardChanged();
    }

    private void NotifyCardChanged()
    {
        Changed?.Invoke();
        CardChanged?.Invoke();
    }

    private void OpenLink(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if ((!editing || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) &&
            e.Uri is { IsAbsoluteUri: true } uri && uri.Scheme is "https" or "http" or "mailto")
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private ScrollViewer CreateFormattingToolbar()
    {
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
        var scroller = new ScrollViewer
        {
            Content = toolbar, Margin = new Thickness(10, 0, 10, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Focusable = false, Background = Brushes.Transparent,
            PanningMode = PanningMode.HorizontalOnly
        };
        var scrollOffset = 0.0;
        scroller.ScrollChanged += (_, _) => scrollOffset = scroller.HorizontalOffset;
        scroller.PreviewMouseWheel += (_, e) =>
        {
            scrollOffset = Math.Clamp(scrollOffset - e.Delta / 120.0 * FormatButtonWidth, 0, scroller.ScrollableWidth);
            scroller.ScrollToHorizontalOffset(scrollOffset);
            e.Handled = true;
        };
        var buttonStyle = (Style)FormattingToolbarStyles["FormatButtonStyle"];
        void AddButton(object content, string hint, Func<NoteEditor.FormattingState, bool?> state, Action apply)
        {
            var button = new FormatButton(() =>
            {
                if (IsActive && !editor.IsKeyboardFocused) editor.Focus();
                apply();
            }, state) { Content = content, ToolTip = hint, Style = buttonStyle, Width = FormatButtonWidth };
            System.Windows.Automation.AutomationProperties.SetName(button, hint);
            toolbar.Children.Add(button);
        }
        void Add(string text, string hint, Func<NoteEditor.FormattingState, bool?> state,
            Action apply, InlineStyle style = InlineStyle.None)
        {
            var label = new TextBlock { Text = text, FontSize = 13 };
            if (style == InlineStyle.Bold) label.FontWeight = FontWeights.Bold;
            if (style == InlineStyle.Italic) label.FontStyle = FontStyles.Italic;
            if (style == InlineStyle.Underline) label.TextDecorations = TextDecorations.Underline;
            if (style == InlineStyle.Strike) label.TextDecorations = TextDecorations.Strikethrough;
            AddButton(label, hint, state, apply);
        }
        FrameworkElement CreateTaskGlyph()
        {
            var foreground = new System.Windows.Data.Binding(nameof(Control.Foreground))
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(ToggleButton), 1)
            };
            var tick = new System.Windows.Shapes.Path
            {
                Width = 7, Height = 6, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse("M 1,4.5 L 3.4,7 L 8.2,2"), StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round
            };
            tick.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, foreground);
            var box = new Border
            {
                Width = 12.5, Height = 12.5, CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1.25), Child = tick
            };
            box.SetBinding(Border.BorderBrushProperty, foreground);
            return box;
        }

        Add("H", "标题 / 正文", state => state.Heading, editor.ToggleHeading);
        Add("B", "粗体", state => state.Bold, () => editor.ToggleMark(InlineStyle.Bold), InlineStyle.Bold);
        Add("I", "斜体", state => state.Italic, () => editor.ToggleMark(InlineStyle.Italic), InlineStyle.Italic);
        Add("U", "下划线", state => state.Underline, () => editor.ToggleMark(InlineStyle.Underline), InlineStyle.Underline);
        Add("S", "删除线", state => state.Strike, () => editor.ToggleMark(InlineStyle.Strike), InlineStyle.Strike);
        Add("•≡", "项目符号列表", state => state.Bullets, () => editor.ToggleList(false));
        Add("1.", "编号列表", state => state.Numbers, () => editor.ToggleList(true));
        AddButton(CreateTaskGlyph(), "待办事项", state => state.Tasks, editor.ToggleTask);
        Add("</>", "行内代码", state => state.Code, () => editor.ToggleMark(InlineStyle.Code));
        return scroller;
    }

    private void QueueFormattingRefresh()
    {
        if (!editing || formattingRefresh != null) return;
        formattingRefresh = Dispatcher.InvokeAsync(() =>
        {
            formattingRefresh = null;
            if (editing) RefreshFormattingToolbar();
        }, DispatcherPriority.Input);
    }

    private void RefreshFormattingToolbar()
    {
        var formatting = editor.ReadFormatting();
        foreach (FormatButton button in ((StackPanel)footer.Content).Children) button.UpdateState(formatting);
    }

    private sealed class FormatButton(Action apply, Func<NoteEditor.FormattingState, bool?> state) : ToggleButton
    {
        internal void UpdateState(NoteEditor.FormattingState formatting) => IsChecked = state(formatting);
        protected override void OnToggle() => apply();
    }

    private static Button IconButton(string glyph, string hint) => new Button {
        Content=glyph, ToolTip=hint, FontFamily=new FontFamily("Segoe MDL2 Assets"), FontSize=12,
        Foreground=HeaderIconForeground,
        Width=28, Height=NoteChrome.BarHeight, Background=Brushes.Transparent, BorderThickness=new Thickness(0), Focusable=false,
        Template=FlatButtonTemplate()
    };
    public static ControlTemplate FlatButtonTemplate()
    {
        var border=new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        var content=new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center); content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template=new ControlTemplate(typeof(Button)) { VisualTree=border };
        var hover=new Trigger { Property=IsMouseOverProperty, Value=true };
        hover.Setters.Add(new Setter(BackgroundProperty,new SolidColorBrush(Color.FromArgb(18,0,0,0)))); template.Triggers.Add(hover);
        return template;
    }
    internal double MeasurePaperHeight(double width, double availableHeight)
    {
        // Bound the first layout as well so opening a long note is cheap.
        paper.Measure(new Size(width, availableHeight));
        return paper.DesiredSize.Height;
    }

    internal void SetTextScale(ScaleTransform scale)
    {
        body.LayoutTransform = scale;
        QueueHeightFit();
    }

    internal void SetHeightLimit(int percent)
    {
        HeightLimitPercent = percent;
        QueueHeightFit();
    }

    private bool CanFit => IsVisible && !disposing && !draggingNote && heightBeforeVerticalResize == null && WindowState == WindowState.Normal;

    private double VerticalPadding => paper.Padding.Top + paper.Padding.Bottom;
    private double TextScale => body.LayoutTransform.Value.M22;
    // The editor reports its text extent before the body's layout transform.
    private double ContentPaperHeight => editor.ExtentHeight * TextScale + VerticalPadding;
    private double MinimumDraggedPaperHeight =>
        2 * BodyLineHeight * TextScale + VerticalPadding;

    private int FitVisibleContent(DesktopIntegration.NoteDisplay display, double contentHeight, bool folded,
        double? reservedHeight = null)
        => folded ? display.WindowHeight(contentHeight, reservedHeight, MinimumDraggedPaperHeight)
            : display.WindowHeight(contentHeight, reservedHeight);

    internal int HeightForContent(DesktopIntegration.NoteDisplay display, double contentHeight)
        => HeightsForContent(display, contentHeight, editor.FoldedSections.Any()).Window;

    private (int Window, int Reading) HeightsForContent(DesktopIntegration.NoteDisplay display, double contentHeight, bool folded)
    {
        var fitted = FitVisibleContent(display, contentHeight, folded, Data.ManualMinimumHeight);
        if (Data.CompactHeight is not double compactHeight) return (fitted, fitted);

        var reading = Math.Min(display.WindowHeight(0, compactHeight, MinimumDraggedPaperHeight), fitted);
        if (!editing) return (reading, reading);
        if (compactEditHeight is not { } resize) return (fitted, reading);

        var growth = contentHeight - resize.ContentAtResize;
        var window = display.WindowHeight(growth > 0.01 ? compactHeight + growth : 0, compactHeight, MinimumDraggedPaperHeight);
        return (Math.Min(window, fitted), reading);
    }

    private void QueueHeightFit()
    {
        if (!CanFit || fittingHeight || heightFit != null) return;
        heightFit = Dispatcher.InvokeAsync(() =>
        {
            heightFit = null;
            if (CanFit && editor.ExtentHeight > 0) FitContentHeight();
        }, DispatcherPriority.Loaded);
    }

    private void CompleteHeightTransition()
    {
        var pending = animatingTargetBounds;
        animatingTargetBounds = null;
        if (pending is { } target)
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                var current = DesktopIntegration.GetNoteDisplay(handle, HeightLimitPercent).Bounds;
                if (!current.Equals(target))
                {
                    fittingHeight = true;
                    try { DesktopIntegration.SetNoteBounds(handle, target); }
                    finally { fittingHeight = false; }
                }
            }
        }
        if (chrome.IsHeightAnimating)
            chrome.SetEditing(editing, animate: false);
    }

    private bool FitContentHeight(bool opening = false)
        => FitContentHeightCore(opening, animateBounds: false, transitionEditing: false, fromReveal: null);

    private bool FitContentHeightCore(bool opening, bool animateBounds, bool transitionEditing, double? fromReveal)
    {
        // Creating the first HWND also raises LocationChanged. Its provisional
        // position must not replace the stored text anchor during restoration.
        fittingHeight = true;
        try
        {
            var handle = new WindowInteropHelper(this).EnsureHandle();
            var display = DesktopIntegration.GetNoteDisplay(handle, HeightLimitPercent);
            chrome.SetSlotHeight(display.BarPixels / display.Scale);
            var contentHeight = opening ? MeasurePaperHeight(display.Width, display.AvailablePaperHeight) : ContentPaperHeight;
            var folds = editor.FoldedSections.ToArray();
            var foldsChanged = !opening && !folds.SequenceEqual(lastFittedFolds);
            lastFittedFolds = folds;
            var shouldAnimate = (animateBounds || animateNextFit || foldsChanged) &&
                !opening && IsVisible && SystemParameters.ClientAreaAnimation;
            animateNextFit = false;
            if (compactEditHeight is { } resize)
            {
                // Fold changes affect the visible height without adding or removing text.
                var baseline = folds.SequenceEqual(resize.Folds) ? resize.ContentAtResize
                    : resize.ContentAtResize + contentHeight - resize.LastContent;
                compactEditHeight = (baseline, contentHeight, folds);
            }
            var preferredTop = display.Bounds.Top + (int)Math.Round((Data.Top - Top) * display.Scale);
            var (height, reading) = HeightsForContent(display, contentHeight, folds.Length != 0);
            var fitted = display.FitWindow(height, preferredTop);
            if (opening) fitted = DesktopIntegration.VisibleBounds(fitted, display.Work);
            var readingHeight = display.PaperHeight(reading);
            if (Data.Height != readingHeight) { Data.Height = readingHeight; Changed?.Invoke(); }

            if (chrome.IsHeightAnimating && animatingTargetBounds is { } pending &&
                fitted.Equals(pending) && chrome.TargetEditing == editing)
            {
                return false;
            }

            editor.SetValue(NoteEditor.HideOverflowScrollbarProperty,
                height < display.MaximumWindowHeight || contentHeight < display.AvailablePaperHeight);

            var currentTarget = animatingTargetBounds ?? display.Bounds;
            var boundsChanged = !fitted.Equals(currentTarget);
            if (!boundsChanged && !chrome.IsHeightAnimating)
            {
                if (transitionEditing) chrome.SetEditing(editing, animateBounds);
                return false;
            }

            var startBounds = display.Bounds;
            var scale = display.Scale;
            var barPx = display.BarPixels;
            var startHeight = startBounds.Bottom - startBounds.Top;
            var endHeight = fitted.Bottom - fitted.Top;
            var startReveal = fromReveal ?? chrome.CurrentReveal;
            var endReveal = editing ? 1d : 0d;
            var startSurface = chrome.SurfaceBounds;
            var startTop = startSurface.Height > 0 ? startSurface.Top : (1 - startReveal) * barPx / scale;
            var startBottom = startSurface.Height > 0 ? startSurface.Bottom : (startHeight - (1 - startReveal) * barPx) / scale;
            var endTop = (1 - endReveal) * barPx / scale;
            var endBottom = (endHeight - (1 - endReveal) * barPx) / scale;

            var travelPx = Math.Max(
                Math.Abs(fitted.Top - startBounds.Top) + Math.Abs(endTop - startTop) * scale,
                Math.Abs((endBottom - endTop) - (startBottom - startTop)) * scale);

            if (shouldAnimate && (travelPx > 2 || chrome.IsHeightAnimating))
            {
                var hostHeight = Math.Max(startHeight, endHeight);
                var initialHostBounds = new DesktopIntegration.Rect
                {
                    Left = fitted.Left,
                    Right = fitted.Right,
                    Top = startBounds.Top,
                    Bottom = startBounds.Top + hostHeight
                };

                // Predict scroll-offset reset before resizing so the reading line
                // stays anchored at frame 0 without waiting for a second layout.
                var newViewportPaper = Math.Max(0, hostHeight / scale - 2 * chrome.SlotHeight - VerticalPadding);
                var newScrollable = Math.Max(0, editor.ExtentHeight - newViewportPaper / TextScale);
                var scrollDeltaDip = (editor.VerticalOffset - Math.Min(editor.VerticalOffset, newScrollable)) * TextScale;
                var startPaperOffset = chrome.PaperOffsetY - scrollDeltaDip;

                var expanding = (endBottom - endTop) > (startBottom - startTop);
                var distanceDip = Math.Max(
                    Math.Abs(fitted.Top - startBounds.Top) / scale,
                    Math.Max(Math.Abs(endTop - startTop), Math.Abs(endBottom - startBottom)));
                var durationMs = expanding
                    ? Math.Clamp(165 + distanceDip * 0.11, 175, 240)
                    : Math.Clamp(155 + distanceDip * 0.09, 165, 215);

                var targetBounds = fitted;
                var startWindowTop = startBounds.Top;
                var targetWindowTop = targetBounds.Top;
                var lastMovedTop = startWindowTop;
                var needsResizeCommit = hostHeight != endHeight;

                Action<double> onProgress = startWindowTop == targetWindowTop ? null : t =>
                {
                    var currentTop = (int)Math.Round(startWindowTop + (targetWindowTop - startWindowTop) * t);
                    if (currentTop == lastMovedTop) return;
                    lastMovedTop = currentTop;
                    var hwnd = new WindowInteropHelper(this).Handle;
                    if (hwnd != IntPtr.Zero && !disposing)
                    {
                        fittingHeight = true;
                        try { DesktopIntegration.SetNotePosition(hwnd, targetBounds.Left, currentTop); }
                        finally { fittingHeight = false; }
                    }
                };

                // Arm the clipped frame-0 state BEFORE resizing the HWND so WM_SIZE
                // never paints a 1-frame unclipped full-height flash, and keep Top
                // unchanged during the resize so the layered surface never shifts.
                animatingTargetBounds = targetBounds;
                chrome.AnimateSheet(new NoteChrome.SheetTransition(
                    startTop, startBottom, endTop, endBottom,
                    startPaperOffset, 0,
                    startReveal, endReveal, editing,
                    () =>
                    {
                        animatingTargetBounds = null;
                        if (disposing) return;
                        var hwnd = new WindowInteropHelper(this).Handle;
                        if (hwnd == IntPtr.Zero) return;
                        if (needsResizeCommit || lastMovedTop != targetWindowTop)
                        {
                            fittingHeight = true;
                            try { DesktopIntegration.SetNoteBounds(hwnd, targetBounds); }
                            finally { fittingHeight = false; }
                        }
                    }, onProgress), durationMs);

                if (hostHeight != startHeight)
                    DesktopIntegration.SetNoteBounds(handle, initialHostBounds);
                return boundsChanged;
            }

            animatingTargetBounds = null;
            if (chrome.IsHeightAnimating) chrome.CancelTransition(updateSurface: false);
            if (!fitted.Equals(startBounds)) DesktopIntegration.SetNoteBounds(handle, fitted);
            if (transitionEditing) chrome.SetEditing(editing, animateBounds);
            else chrome.CancelTransition(updateSurface: true);
            return boundsChanged;
        }
        finally { fittingHeight = false; }
    }

    public void Open(bool edit = false, bool activate = true, bool atCursor = false)
    {
        if (activate) SetMousePassthrough(false);
        var stateChanged = !Data.IsOpen;
        Data.IsOpen = true;
        ShowActivated = activate;
        if (!IsVisible)
        {
            SetEditing(edit, animate:false);
            if (atCursor) DesktopIntegration.PlaceAtCursor(this);
            else FitContentHeight(opening:true);
        }
        Show();
        WindowState = WindowState.Normal;
        DesktopIntegration.EnsureNoteTopmost(new WindowInteropHelper(this).Handle);
        if (activate) Activate();
        if (edit) { BeginEditing(); editor.Focus(); }
        QueueHeightFit();
        if (stateChanged) NotifyCardChanged();
        else Changed?.Invoke();
    }

    internal void HideTemporarily()
    {
        SetEditing(false, animate: false);
        Hide();
    }

    internal void RestoreTemporarily()
    {
        if (!Data.IsOpen || IsVisible) return;
        ShowActivated = false;
        Show();
        WindowState = WindowState.Normal;
        DesktopIntegration.EnsureNoteTopmost(new WindowInteropHelper(this).Handle);
        QueueHeightFit();
    }

    private void UpdatePlaceholder() => placeholder.Visibility=!editing && Data.Markdown.Length==0 ? Visibility.Visible : Visibility.Collapsed;
    private void BeginEditing() => SetEditing(true);
    private void FinishEditing() => SetEditing(false);
    private bool SetEditing(bool value, bool animate = true)
    {
        resumeEditingOnActivation = false;
        if (editing == value && animate && !chrome.IsHeightAnimating) return false;
        var previousReveal = chrome.CurrentReveal;
        editing = value;
        compactEditHeight = null;
        editor.IsReadOnly = !value;
        editor.ContextMenu = value ? editContext : chrome.ContextMenu;
        var shouldAnimate = animate && IsVisible && SystemParameters.ClientAreaAnimation;
        if (!animate) CompleteHeightTransition();

        var boundsChanged = false;
        if (Data.CompactHeight.HasValue && CanFit && editor.ExtentHeight > 0)
        {
            boundsChanged = FitContentHeightCore(
                opening: false,
                animateBounds: shouldAnimate,
                transitionEditing: true,
                fromReveal: previousReveal);
        }
        else
        {
            chrome.SetEditing(value, shouldAnimate);
            if (Data.CompactHeight.HasValue) QueueHeightFit();
        }

        UpdatePlaceholder();
        if (value) QueueFormattingRefresh();
        return boundsChanged;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!disposing) { e.Cancel=true; SetEditing(false, animate:false); Data.IsOpen=false; Hide(); NotifyCardChanged(); }
        base.OnClosing(e);
    }
    internal void PrepareForShutdown() => disposing = true;
    public void DisposeWindow() { PrepareForShutdown(); Close(); }
}
