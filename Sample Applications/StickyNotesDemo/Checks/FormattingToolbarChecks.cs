using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StickyNotesDemo;

internal static partial class Checks
{
    private static void TestInlineCodeAppearance(string output)
    {
        const string sample = "## Terrain 快捷键速记\n\n- 按 \u0060[\u0060 缩小，按 \u0060]\u0060 放大";
        static bool HasCodeBackground(Run run) => Equals(run.Background, MarkdownView.InlineCodeBackground);
        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);

        var note = new Window2(new NoteData { Markdown = sample, Color = "#EEE8FB" });
        Render((FrameworkElement)note.Content, 296, 216, Path.Combine(output, "inline-code-preview.png"));
        var editor = Find<RichTextBox>((DependencyObject)note.Content);
        var entry = (Paragraph)((List)editor.Document.Blocks.LastBlock).ListItems.FirstListItem.Blocks.FirstBlock;
        var keys = entry.Inlines.OfType<Run>().Where(run => run.Text is "[" or "]").ToArray();
        Assert(keys.Length == 2 && keys.All(run => HasCodeBackground(run) && Equals(run.Foreground, editor.Document.Foreground)),
            "single-character code uses its own background and inherits normal dark text");
        var tint = ((SolidColorBrush)keys[0].Background).Color;
        var inkLuminance = Luminance(((SolidColorBrush)editor.Document.Foreground).Color) + .05;
        var paperBrightness = 1 - tint.A / 255.0;
        Assert(tint.R == 0 && tint.G == 0 && tint.B == 0 && NoteData.Colors.All(color =>
        {
            var paper = (Color)ColorConverter.ConvertFromString(color);
            var chip = Color.FromRgb((byte)Math.Round(paper.R * paperBrightness),
                (byte)Math.Round(paper.G * paperBrightness), (byte)Math.Round(paper.B * paperBrightness));
            var chipLuminance = Luminance(chip) + .05;
            return (Luminance(paper) + .05) / chipLuminance is >= 1.25 and <= 1.45 && chipLuminance / inkLuminance >= 8;
        }), "the inline background remains distinct from every paper color while keeping dark text legible");

        var previewRow = (Paragraph)((List)note.CreatePreview().Blocks.LastBlock).ListItems.FirstListItem.Blocks.FirstBlock;
        Assert(previewRow.Inlines.OfType<Run>().Where(run => run.Text is "[" or "]").Count(run =>
            HasCodeBackground(run) && Equals(run.Foreground, editor.Document.Foreground)) == 2,
            "the library preview preserves the inline background and dark text");

        var editing = new EditorSession("按 \\[ 缩小");
        var symbol = editing.Body().Inlines.OfType<Run>().Single(run => run.Text.Contains('['));
        var start = symbol.ContentStart.GetPositionAtOffset(symbol.Text.IndexOf('['));
        editing.Editor.Selection.Select(start, start.GetPositionAtOffset(1));
        Assert(editing.Editor.Selection.Text == "[", "selects the single opening bracket before applying code");
        var toggle = FormatToggle(FindFormatButton(FormattingBar(editing.Window), "行内代码"));
        toggle.Toggle();
        Assert(editing.Body().Inlines.OfType<Run>().Any(run => run.Text == "[" &&
            HasCodeBackground(run) && Equals(run.Foreground, editing.Editor.Document.Foreground)),
            "the toolbar adds the inline background while retaining the selected symbol's dark text");
        toggle.Toggle();
        Assert(editing.Window.PlainText == "按 [ 缩小" && editing.Body().Inlines.OfType<Run>().All(run =>
            !Equals(run.Background, MarkdownView.InlineCodeBackground) && Equals(run.Foreground, editing.Editor.Document.Foreground)),
            "clearing inline code in the toolbar restores standard text and its original color");

        var links = MarkdownView.Render("[\u0060打开\u0060](https://example.test)");
        var link = (Hyperlink)((Paragraph)links.Blocks.FirstBlock).Inlines.FirstInline;
        var label = (Run)link.Inlines.FirstInline;
        Assert(HasCodeBackground(label) && Equals(label.Foreground, link.Foreground),
            "a rendered code link preserves its inherited link color");
        editing.Window.DisposeWindow();
        note.DisposeWindow();
    }

    private static void TestDisabledFormattingShortcuts()
    {
        var note = new EditorSession("正文");
        try
        {
            note.Select(note.Body(), note.Body());
            var selected = note.Editor.Selection.Text;
            void Check(Key[] keys, ModifierKeys modifiers)
            {
                foreach (var key in keys)
                {
                    note.Key(key, modifiers);
                    Assert(note.Markdown == "正文" && note.Editor.Selection.Text == selected && !note.Editor.CanUndo,
                        $"{modifiers}+{key} leaves the selected text and formatting intact");
                }
            }

            Check([Key.B, Key.I, Key.U, Key.E, Key.J, Key.L, Key.R, Key.T, Key.OemOpenBrackets,
                Key.OemCloseBrackets, Key.OemPlus, Key.D1, Key.D2, Key.D5], ModifierKeys.Control);
            Check([Key.X, Key.D7, Key.D8, Key.D9, Key.L, Key.N, Key.R, Key.T, Key.OemPlus], ControlShift);
            Check([Key.D0, Key.D1, Key.D2, Key.D3, Key.D4, Key.D5, Key.D6], ModifierKeys.Control | ModifierKeys.Alt);
        }
        finally { note.Window.DisposeWindow(); }
    }

    private static void TestFormattingToolbar(string output)
    {
        TestDisabledFormattingShortcuts();
        var note = new EditorSession("## 标题\n\n正文\n\n- 项目\n\n1. 编号\n\n- [x] 完成\n\n```cs\nvar x = 1;\n```");
        var bar = FormattingBar(note.Window);
        var heading = FindFormatButton(bar, "标题");
        var bold = FindFormatButton(bar, "粗体");
        var bullets = FindFormatButton(bar, "项目符号");
        var numbers = FindFormatButton(bar, "编号");
        var tasks = FindFormatButton(bar, "待办");
        var code = FindFormatButton(bar, "行内代码");
        note.End(note.Body());
        DrainFormatting();
        Assert(heading.IsChecked == true && bold.IsChecked == false, "heading shows active without treating its font weight as bold");
        note.Select(note.Body(), note.Body(1));
        DrainFormatting();
        Assert(heading.IsChecked == null && FormatToggle(heading).ToggleState == ToggleState.Indeterminate,
               "heading and body selection has an accessible mixed state");

        note.End(note.Row(2));
        DrainFormatting();
        Assert(bullets.IsChecked == true && numbers.IsChecked == false && tasks.IsChecked == false, "caret in a bullet shows the bullet button only");
        note.End(note.Row(3));
        DrainFormatting();
        Assert(bullets.IsChecked == false && numbers.IsChecked == true && tasks.IsChecked == false, "caret in numbering updates the active list button");
        note.End(note.Row(4));
        DrainFormatting();
        Assert(bullets.IsChecked == false && numbers.IsChecked == false && tasks.IsChecked == true, "checked task has the same task format as an unchecked row");
        note.Select(note.Row(2), note.Row(4));
        DrainFormatting();
        Assert(bullets.IsChecked == null && numbers.IsChecked == null && tasks.IsChecked == null, "each list type in a mixed selection is indicated");
        note.End(note.Body(5));
        DrainFormatting();
        Assert(code.IsChecked == false && bar.Children.OfType<ToggleButton>().All(button => button.IsChecked == false),
               "a fenced code block does not activate inline code or list buttons");

        note = new EditorSession("");
        bar = FormattingBar(note.Window);
        bold = FindFormatButton(bar, "粗体");
        var italic = FindFormatButton(bar, "斜体");
        var underline = FindFormatButton(bar, "下划线");
        var strike = FindFormatButton(bar, "删除线");
        code = FindFormatButton(bar, "行内代码");
        FormatToggle(bold).Toggle();
        FormatToggle(italic).Toggle();
        FormatToggle(underline).Toggle();
        FormatToggle(strike).Toggle();
        FormatToggle(code).Toggle();
        DrainFormatting();
        Assert(new[] { bold, italic, underline, strike, code }.All(button => button.IsChecked == true) && note.Markdown == "",
               "pending typing marks activate before text is inserted");
        var languageBefore = note.Editor.CaretPosition.Parent.GetValue(FrameworkElement.LanguageProperty);
        note.Type("code");
        Assert(note.Markdown == "<s><u><em><strong>`code`</strong></em></u></s>" &&
               new[] { bold, italic, underline, strike, code }.All(button => button.IsChecked == true),
               $"the active typing marks are applied to the new text ({note.Markdown}, {bold.IsChecked}/{italic.IsChecked}/{underline.IsChecked}/{strike.IsChecked}/{code.IsChecked}, document language {languageBefore}, input language {InputLanguageManager.Current.CurrentInputLanguage.Name})");
        note.ToggleFormat("粗体");
        Assert(bold.IsChecked == false && italic.IsChecked == true && code.IsChecked == true && note.Markdown.Contains("<strong>", StringComparison.Ordinal),
               "switching off bold at the caret leaves the earlier text and other typing marks intact");
        note.Key(Key.Right);
        Assert(bold.IsChecked == true, "navigation at the end of the text clears the pending override and refreshes the toolbar");

        note = new EditorSession("<u>甲</u><s><u>乙</u></s>");
        bar = FormattingBar(note.Window);
        underline = FindFormatButton(bar, "下划线");
        strike = FindFormatButton(bar, "删除线");
        note.Select(note.Body(), note.Body());
        DrainFormatting();
        Assert(underline.IsChecked == true && strike.IsChecked == null, "overlapping marks each report their own coverage");
        FormatToggle(underline).Toggle();
        DrainFormatting();
        Assert(underline.IsChecked == false && strike.IsChecked == null && note.Markdown == "甲<s>乙</s>",
               "turning off a fully active mark preserves the partly applied mark");
        FormatToggle(strike).Toggle();
        DrainFormatting();
        Assert(strike.IsChecked == true, "activating a partly applied mark applies it to the full selection");
        note.Key(Key.Z, ModifierKeys.Control);
        Assert(strike.IsChecked == null, "undo updates the toolbar without moving the selection");
        note.Key(Key.Z, ControlShift);
        Assert(strike.IsChecked == true, "redo restores the active style");

        note = new EditorSession("");
        bar = FormattingBar(note.Window);
        heading = FindFormatButton(bar, "标题");
        note.Type("##", drain: false);
        note.Key(Key.Space);
        Assert(heading.IsChecked == true, "Markdown autoformat updates the toolbar");
        note.Type("标题");
        note.Key(Key.Enter);
        Assert(heading.IsChecked == false, "leaving a heading updates the toolbar for the new body paragraph");

        note = new EditorSession("- [ ] <em><strong>整理参考</strong> 并补充说明</em>\n- [x] <em>已保存便签</em>");
        bar = FormattingBar(note.Window);
        note.Select(note.Row(0), note.Row(0, 1));
        DrainFormatting();
        Render((FrameworkElement)note.Window.Content, 320, 320, Path.Combine(output, "formatting-toolbar-preview.png"));
        var inactive = FindFormatButton(bar, "标题");
        var mixed = FindFormatButton(bar, "粗体");
        var active = FindFormatButton(bar, "斜体");
        var activeTasks = FindFormatButton(bar, "待办");
        Assert(mixed.IsChecked == null && active.IsChecked == true && activeTasks.IsChecked == true,
               "toolbar shows partial inline, full inline and block styles together");
        Assert(Highlight(active).Background is SolidColorBrush { Color.A: 255 } &&
               Highlight(mixed).BorderBrush is SolidColorBrush { Color.A: 255 } &&
               Highlight(mixed).Background is SolidColorBrush { Color.A: 0 } &&
               Highlight(inactive).BorderBrush is SolidColorBrush { Color.A: 0 },
               "offscreen WPF template draws different active, mixed and inactive states");
        var uncheckedTask = (CheckBox)note.Row(0).Inlines.OfType<InlineUIContainer>().Single().Child;
        var checkedTask = (CheckBox)note.Row(0, 1).Inlines.OfType<InlineUIContainer>().Single().Child;
        var uncheckedBox = (Border)uncheckedTask.Template.FindName("Box", uncheckedTask);
        var checkedBox = (Border)checkedTask.Template.FindName("Box", checkedTask);
        Assert(IsGray(Highlight(active).Background) && IsGray(Highlight(mixed).BorderBrush) &&
               IsGray(uncheckedBox.BorderBrush) && IsGray(checkedBox.Background),
               "format controls and task checkboxes use neutral state colors");
        TestToolbarScrolling(output);
    }

    private static void TestToolbarScrolling(string output)
    {
        var note = new EditorSession("正文\n\n" + string.Join("\n", Enumerable.Range(1, 24).Select(i => $"- 项目 {i}")));
        var surface = (FrameworkElement)note.Window.Content;
        var scroller = FormattingScroller(note.Window);
        var bar = FormattingBar(note.Window);
        var buttons = bar.Children.OfType<ToggleButton>().ToArray();
        Render(surface, 320, 220, Path.Combine(output, "toolbar-default.png"));
        var originalWidths = buttons.Select(button => button.ActualWidth).ToArray();
        Render(surface, 600, 220, Path.Combine(output, "toolbar-wide.png"));
        Assert(buttons.Select(button => button.ActualWidth).SequenceEqual(originalWidths) &&
               scroller.ScrollableWidth == 0 && buttons[0].TranslatePoint(new Point(), scroller).X == 0,
               "widening a note keeps fixed-width toolbar buttons aligned to the left");
        Render(surface, 200, 220, Path.Combine(output, "toolbar-narrow-left.png"));
        Assert(buttons.Select(button => button.ActualWidth).SequenceEqual(originalWidths) && scroller.ScrollableWidth > 0,
               "narrow notes clip the toolbar instead of squeezing or wrapping its buttons");

        note.Select(note.Body(), note.Body());
        var selection = note.Editor.Selection.Text;
        var bodyOffset = note.Editor.VerticalOffset;
        bool Wheel(int delta, bool layout = true)
        {
            var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            bar.RaiseEvent(args);
            if (layout) surface.UpdateLayout();
            return args.Handled;
        }
        Assert(Wheel(-120) && scroller.HorizontalOffset > 0 && note.Editor.VerticalOffset == bodyOffset &&
               note.Editor.Selection.Text == selection,
               "wheel over the toolbar scrolls horizontally without moving the note body or selection");
        Assert(Wheel(120) && scroller.HorizontalOffset == 0, "reverse wheel returns to the first toolbar button");
        Wheel(-120, layout: false);
        Wheel(-120, layout: false);
        surface.UpdateLayout();
        Assert(scroller.HorizontalOffset == 2 * originalWidths[0], "rapid wheel events retain the full toolbar scroll distance");
        Wheel(30);
        Assert(scroller.HorizontalOffset == 1.75 * originalWidths[0], "high-resolution wheel deltas retain fractional scrolling");
        Wheel(-1200);
        Render(surface, 200, 220, Path.Combine(output, "toolbar-narrow-right.png"));
        var lastBounds = new Rect(buttons[^1].TranslatePoint(new Point(), scroller), buttons[^1].RenderSize);
        Assert(scroller.HorizontalOffset == scroller.ScrollableWidth && lastBounds.Left >= 0 && lastBounds.Right <= scroller.ViewportWidth,
               "scrolling clamps at the end and fully exposes the last format button");
        FormatToggle(buttons[^1]).Toggle();
        DrainFormatting();
        Assert(buttons[^1].IsChecked == true && note.Markdown.StartsWith("`正文`", StringComparison.Ordinal),
               "a scrolled-in format button edits the retained selection and displays its active state");
        Render(surface, 600, 220, Path.Combine(output, "toolbar-expanded.png"));
        Assert(scroller.HorizontalOffset == 0 && scroller.ScrollableWidth == 0 &&
               buttons.Select(button => button.ActualWidth).SequenceEqual(originalWidths),
               "expanding a scrolled note restores the whole toolbar without stretching buttons");
        note.Window.DisposeWindow();
    }

    private static ScrollViewer FormattingScroller(Window2 window)
        => (ScrollViewer)typeof(Window2).GetField("footer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(window);

    private static StackPanel FormattingBar(Window2 window) => (StackPanel)FormattingScroller(window).Content;

    private static ToggleButton FindFormatButton(Panel bar, string name)
        => bar.Children.OfType<ToggleButton>().Single(button => ((string)button.ToolTip).StartsWith(name, StringComparison.Ordinal));

    private static IToggleProvider FormatToggle(ToggleButton button)
        => (IToggleProvider)new ToggleButtonAutomationPeer(button).GetPattern(PatternInterface.Toggle);

    private static Border Highlight(ToggleButton button) => (Border)button.Template.FindName("Highlight", button);

    private static bool IsGray(Brush brush)
        => brush is SolidColorBrush solid && solid.Color.R == solid.Color.G && solid.Color.G == solid.Color.B;

    private static void DrainFormatting() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}
