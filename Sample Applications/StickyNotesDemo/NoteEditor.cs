using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using static StickyNotesDemo.MarkdownView;

namespace StickyNotesDemo;

internal sealed partial class NoteEditor : RichTextBox
{
    private const string Backtick = "\u0060";
    private const string FormattedNoteClipboard = "StickIt.Markdown";
    private const uint ChineseImeToggle = 0x10; // IME_CHOTKEY_IME_NONIME_TOGGLE
    private const int SimplifiedChinese = 0x0804;
    private const uint HotkeyControl = 0x0002;
    private const uint HotkeyRight = 0x4000;
    private const uint HotkeyLeft = 0x8000;

    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("imm32.dll")] private static extern bool ImmIsIME(IntPtr layout);
    [DllImport("imm32.dll")] private static extern bool ImmGetHotKey(uint id, out uint modifiers, out uint key, out IntPtr layout);

    internal static readonly DependencyProperty HideOverflowScrollbarProperty =
        DependencyProperty.Register("HideOverflowScrollbar", typeof(bool), typeof(NoteEditor));
    private static readonly ResourceDictionary TaskStyles = new()
    {
        Source = new Uri("pack://application:,,,/Stick It;component/Assets/TaskStyles.xaml")
    };
    private static readonly ResourceDictionary ScrollBarStyles = new()
    {
        Source = new Uri("pack://application:,,,/Stick It;component/Assets/ScrollBarStyles.xaml")
    };
    private readonly Queue<Action> markdownEdits = new();
    private DispatcherOperation markdownCommit;
    private bool typingPending;
    private bool updatingTask;
    private int changeDepth;
    private string plainText;

    internal NoteEditor(string markdown) : base(Render(markdown))
    {
        // WPF stamps a different input language onto the first typed run,
        // which clears pending character formatting. Match the input layout
        // when loading a note so its first keystroke keeps those marks.
        Document.Language = XmlLanguage.GetLanguage(InputLanguageManager.Current.CurrentInputLanguage.IetfLanguageTag);
        IsReadOnly = true;
        IsDocumentEnabled = true;
        AcceptsTab = true;
        // Keep WPF's ResetFormat binding out of the Ctrl+Space input path.
        InputBindings.Add(new KeyBinding(ApplicationCommands.NotACommand, Key.Space, ModifierKeys.Control));
        Padding = new Thickness(0);
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        // The scrollbar gutter stays the same width when the thumb is hidden.
        VerticalScrollBarVisibility = ScrollBarVisibility.Visible;
        Resources.MergedDictionaries.Add(TaskStyles);
        Resources.MergedDictionaries.Add(ScrollBarStyles);
        var scrollStyle = new Style(typeof(ScrollBar), (Style)ScrollBarStyles[typeof(ScrollBar)]);
        scrollStyle.Triggers.Add(new Trigger
        {
            Property = RangeBase.MaximumProperty, Value = 0d,
            Setters = { new Setter(OpacityProperty, 0d), new Setter(IsHitTestVisibleProperty, false) }
        });
        foreach (var property in new[] { IsReadOnlyProperty, HideOverflowScrollbarProperty })
        {
            scrollStyle.Triggers.Add(new DataTrigger
            {
                Binding = new Binding { Path = new PropertyPath(property), Source = this }, Value = true,
                Setters = { new Setter(OpacityProperty, 0d), new Setter(IsHitTestVisibleProperty, false) }
            });
        }
        Resources.Add(typeof(ScrollBar), scrollStyle);
        TextChanged += (_, e) =>
        {
            plainText = null;
            typingPending = false;
            if (changeDepth != 0) return;
            if (e.UndoAction is UndoAction.Undo or UndoAction.Redo) NoteLists.RefreshTaskStyles(Document);
            else if (OrphanedFolds().Any())
            {
                Change(RestoreOrphanedFolds, preserveSelection: true);
                return;
            }
            DocumentEdited?.Invoke();
            QueueMarkdownInput(e);
        };
        CommandManager.AddPreviewExecutedHandler(this, OnEditingCommand);
        AddHandler(TextCompositionManager.TextInputEvent,
            new TextCompositionEventHandler((_, _) => typingPending = !IsReadOnly), handledEventsToo: true);
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(TaskChanged));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(TaskChanged));
        DataObject.AddCopyingHandler(this, (_, e) =>
            e.DataObject.SetData(FormattedNoteClipboard, MarkdownWriter.WriteSelection(Document, Selection), false));
        DataObject.AddPastingHandler(this, Paste);
    }

    internal event Action DocumentEdited;
    internal event Action ExitEditRequested;
    internal string PlainText
    {
        get
        {
            if (plainText != null) return plainText;
            var document = CompleteDocument;
            return plainText = new TextRange(document.ContentStart, document.ContentEnd).Text.TrimEnd('\r', '\n');
        }
    }
    internal string Markdown => MarkdownWriter.Write(Document);

    private bool HandleChineseImeToggle(KeyEventArgs e)
    {
        if (!IsKeyboardFocused || !InputMethod.GetIsInputMethodEnabled(this)) return false;

        var layout = GetKeyboardLayout(0);
        if ((layout.ToInt64() & 0xffff) != SimplifiedChinese || !ImmIsIME(layout) ||
            !ImmGetHotKey(ChineseImeToggle, out var modifiers, out var key, out _) ||
            key != KeyInterop.VirtualKeyFromKey(Key.Space) ||
            (modifiers & ~(HotkeyLeft | HotkeyRight)) != HotkeyControl)
            return false;

        var side = modifiers & (HotkeyLeft | HotkeyRight);
        if ((side == HotkeyLeft && !e.KeyboardDevice.IsKeyDown(Key.LeftCtrl)) ||
            (side == HotkeyRight && !e.KeyboardDevice.IsKeyDown(Key.RightCtrl)))
            return false;

        // Microsoft Pinyin can leave the registered IMM hotkey unhandled in
        // WPF's TSF path. Toggle the focused input context before translation.
        if (!e.IsRepeat)
        {
            var input = InputMethod.Current;
            input.ImeState = input.ImeState == InputMethodState.On ? InputMethodState.Off : InputMethodState.On;
        }
        return true;
    }

    protected override void OnSelectionChanged(RoutedEventArgs e)
    {
        // The zero-width task marker is drawn in the gutter. Its leading text
        // position must never accept label text, even after Home or a mouse hit.
        // Compare with the marker boundary: WPF can normalize the same insertion
        // position to either side of a formatting span around the label.
        if (!IsReadOnly && changeDepth == 0 && Selection.Start.Paragraph is { } paragraph &&
            NoteLists.TaskOf(paragraph) is { } marker && Selection.Start.CompareTo(marker.ElementEnd) < 0)
        {
            var start = NoteLists.TextStart(paragraph);
            var end = Selection.End.CompareTo(start) < 0 ? start : Selection.End;
            if (IsBackwardSelection()) Selection.Select(end, start);
            else Selection.Select(start, end);
        }
        base.OnSelectionChanged(e);
    }

    private void TaskChanged(object sender, RoutedEventArgs e)
    {
        if (updatingTask || changeDepth != 0 ||
            e.OriginalSource is not CheckBox { Parent: InlineUIContainer marker } checkbox ||
            marker.ContentStart.Paragraph is not { } paragraph) return;
        updatingTask = true;
        try
        {
            var completed = checkbox.IsChecked == true;
            // CheckBox state itself is outside WPF's text undo tree. Retain the
            // old marker's state and replace its text element as one undo unit.
            checkbox.IsChecked = !completed;
            Change(() =>
            {
                var inlines = marker.Parent is Span span ? span.Inlines : paragraph.Inlines;
                inlines.InsertBefore(marker, TaskMarker(completed));
                inlines.Remove(marker);
            }, preserveSelection: true);
        }
        finally { updatingTask = false; }
    }

    private IEnumerable<Paragraph> SelectedParagraphs()
    {
        if (Selection.IsEmpty)
        {
            if (CaretPosition.Paragraph is { } paragraph) yield return paragraph;
            yield break;
        }
        var found = new HashSet<Paragraph>();
        var end = Selection.End;
        if (end.Paragraph is { } last && end.CompareTo(NoteLists.TextStart(last)) <= 0)
            end = last.ElementStart;
        for (var point = Selection.Start; point != null && point.CompareTo(end) < 0;
             point = point.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (point.Paragraph is { } paragraph && found.Add(paragraph)) yield return paragraph;
        }
    }

    private void QueueMarkdownInput(TextChangedEventArgs e)
    {
        if (IsReadOnly || !Selection.IsEmpty || e.UndoAction is UndoAction.Undo or UndoAction.Redo ||
            CaretPosition.Paragraph is not { } paragraph || FormatOf(paragraph) is CodeBlockInfo)
            return;

        var caret = CaretPosition;
        var textStart = NoteLists.TextStart(paragraph);
        if (ReadHeadingMarker(paragraph, textStart) is { } heading && WasInserted(e, heading.Space, heading.End))
        {
            ApplyAfterInput(textStart, heading.End, (marker, atTrigger) =>
                ApplyBlockShortcut(paragraph, marker, atTrigger, () => SetParagraphHeading([paragraph], heading.Level)));
            return;
        }

        var beforeTrigger = caret.GetNextInsertionPosition(LogicalDirection.Backward);
        if (beforeTrigger?.Paragraph != paragraph) return;
        var input = new TextRange(beforeTrigger, caret).Text;
        if (input == "\u3000") input = " ";
        if (input is not (" " or Backtick)) return;

        if (!WasInserted(e, beforeTrigger, caret) || beforeTrigger.CompareTo(textStart) < 0) return;
        var prefix = NoteLists.InlineText(textStart, beforeTrigger);
        if (input == " " && QueueBlockShortcut(paragraph, prefix, caret)) return;
        var candidate = input == Backtick ? prefix + input : prefix;
        if (candidate.Length == 0 || candidate[^1] is not ('*' or '_' or '~' or '+' or (char)0x60 or ')' or '>') ||
            ReadInlineShortcut(candidate, input == Backtick) is not { } shortcut)
            return;

        var start = MoveBackByText(beforeTrigger, prefix.Length - shortcut.Start);
        if (start == null) return;
        ApplyAfterInput(start, caret, (range, atTrigger) =>
        {
            var selectionStart = Selection.Start.GetPositionAtOffset(0, LogicalDirection.Forward);
            var selectionEnd = Selection.End.GetPositionAtOffset(0, LogicalDirection.Forward);
            var backward = IsBackwardSelection();
            range.Text = "";
            if (input == " ") shortcut.Content.Inlines.Add(new Run(" "));
            InsertInlines(shortcut.Content, range.Start);
            if (input == Backtick)
            {
                Selection.ApplyPropertyValue(TextElement.FontFamilyProperty, Document.FontFamily);
                Selection.ApplyPropertyValue(TextElement.FontSizeProperty, paragraph.FontSize);
                Selection.ApplyPropertyValue(TextElement.BackgroundProperty, Brushes.Transparent);
            }
            if (!atTrigger)
            {
                if (backward) Selection.Select(selectionEnd, selectionStart);
                else Selection.Select(selectionStart, selectionEnd);
            }
        });
    }

    private bool QueueBlockShortcut(Paragraph paragraph, string prefix, TextPointer end)
    {
        Action format;
        if (prefix is "-" or "*" or "+")
            format = () => ApplyList([paragraph], NoteLists.Kind.Bullets);
        else if (prefix.Length is >= 2 and <= 10 && prefix[^1] is '.' or ')' &&
                 prefix[..^1].All(char.IsAsciiDigit) && int.TryParse(prefix[..^1], out var start) && start > 0)
            format = () => ApplyList([paragraph], NoteLists.Kind.Numbers, start);
        else if (prefix is "[]" or "[ ]" or "[x]" or "- [ ]" or "- [x]")
            format = () =>
            {
                ApplyList([paragraph], NoteLists.Kind.Tasks);
                ((CheckBox)NoteLists.TaskOf(paragraph).Child).IsChecked = prefix.Contains('x');
            };
        else if (prefix == ">")
            format = () => WrapQuote(paragraph);
        else if (prefix == "---" && CanInsertDivider(paragraph))
            format = () => CaretPosition = ReplaceDividerMarker(paragraph);
        else if (TryParseCodeFence(prefix, out var language))
            format = () => SetCodeBlock(paragraph, language);
        else return false;

        ApplyAfterInput(NoteLists.TextStart(paragraph), end, (marker, atTrigger) => ApplyBlockShortcut(paragraph, marker, atTrigger, format));
        return true;
    }

    private static bool TryParseCodeFence(string prefix, out string language)
    {
        language = "";
        if (!prefix.StartsWith(Backtick + Backtick + Backtick, StringComparison.Ordinal)) return false;
        var info = prefix[3..];
        if (info.Any(c => c == (char)0x60 || char.IsWhiteSpace(c))) return false;
        language = info;
        return true;
    }

    private bool WasInserted(TextChangedEventArgs e, TextPointer start, TextPointer end)
    {
        var first = Document.ContentStart.GetOffsetToPosition(start);
        var last = Document.ContentStart.GetOffsetToPosition(end);
        return e.Changes.Any(change => change.AddedLength > 0 && change.Offset <= first && change.Offset + change.AddedLength >= last);
    }

    private static (TextPointer Space, TextPointer End, int Level)? ReadHeadingMarker(Paragraph paragraph, TextPointer start)
    {
        var point = start;
        for (var level = 0; level <= 6; level++)
        {
            var next = point.GetNextInsertionPosition(LogicalDirection.Forward);
            if (next == null || next.CompareTo(paragraph.ContentEnd) > 0) return null;
            var character = new TextRange(point, next).Text;
            if (level > 0 && character is " " or "\u3000") return (point, next, level);
            if (character != "#") return null;
            point = next;
        }
        return null;
    }

    private void ApplyBlockShortcut(Paragraph paragraph, TextRange marker, bool caretAtMarker, Action format)
    {
        marker.Text = "";
        var selection = caretAtMarker ? null : SaveSelection();
        format();
        if (selection != null) RestoreSelection(selection);
        else if (IsAttached(paragraph)) CaretPosition = NoteLists.TextStart(paragraph);
    }

    private void ApplyAfterInput(TextPointer start, TextPointer end, Action<TextRange, bool> apply)
    {
        var document = Document;
        start = start.GetPositionAtOffset(0, LogicalDirection.Forward);
        end = end.GetPositionAtOffset(0, LogicalDirection.Backward);
        var original = new TextRange(start, end).Text;

        // WPF batches keystrokes. Wait for the native edit to finish, and keep
        // this range anchored before any characters typed after the shortcut.
        markdownEdits.Enqueue(() =>
        {
            if (IsReadOnly || !ReferenceEquals(Document, document) || start.CompareTo(end) >= 0) return;
            var range = new TextRange(start, end);
            if (range.Text != original) return;
            var caretAtTrigger = Selection.IsEmpty && CaretPosition.CompareTo(end) == 0;
            Change(() => apply(range, caretAtTrigger));
        });
        markdownCommit ??= Dispatcher.InvokeAsync(CommitMarkdown, DispatcherPriority.Input);
    }

    private void CommitTyping()
    {
        if (typingPending)
        {
            // Let the native text input queued before this command commit.
            typingPending = false;
            Dispatcher.Invoke(static () => { }, DispatcherPriority.Background);
        }
        CommitMarkdown();
    }

    private void CommitMarkdown()
    {
        markdownCommit?.Abort();
        markdownCommit = null;
        while (markdownEdits.TryDequeue(out var edit)) edit();
    }

    private void WrapQuote(Paragraph paragraph)
    {
        var blocks = NoteLists.BlocksOf(paragraph);
        var quote = Quote();
        blocks.InsertBefore(paragraph, quote);
        blocks.Remove(paragraph);
        quote.Blocks.Add(paragraph);
        CaretPosition = paragraph.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
    }

    internal void PastePlainText(string explicitText = null)
    {
        if (IsReadOnly) return;
        CommitTyping();
        string text = explicitText;
        if (text == null)
        {
            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText)) text = Clipboard.GetText(TextDataFormat.UnicodeText);
                else if (Clipboard.ContainsText()) text = Clipboard.GetText();
            }
            catch (ExternalException) { return; }
        }
        if (string.IsNullOrEmpty(text)) return;
        Change(() => InsertPlainText(text));
    }

    private void InsertPlainText(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var inCode = CaretPosition.Paragraph is { } current && FormatOf(current) is CodeBlockInfo;
        if (!Selection.IsEmpty) Selection.Text = "";
        if (CaretPosition.Paragraph == null)
        {
            if (Document.Blocks.Count == 0)
            {
                var empty = new Paragraph();
                Document.Blocks.Add(empty);
                CaretPosition = empty.ContentStart;
            }
            else CaretPosition = CaretPosition.InsertParagraphBreak();
        }
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) CaretPosition = inCode ? CaretPosition.InsertLineBreak() : CaretPosition.InsertParagraphBreak();
            if (lines[i].Length == 0) continue;
            Selection.Text = lines[i];
            CaretPosition = Selection.End;
        }
    }

    internal Hyperlink HyperlinkAtCaret()
        => HyperlinkAt(CaretPosition) ?? (!Selection.IsEmpty ? HyperlinkAt(Selection.Start) : null);

    internal Hyperlink HyperlinkAtPoint(Point point)
        => GetPositionFromPoint(point, snapToText: false) is { } position ? HyperlinkAt(position) : null;

    private static Hyperlink HyperlinkAt(TextPointer position)
    {
        if (position == null) return null;
        if (ContainingHyperlink(position) is { } direct) return direct;
        if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart &&
            position.GetAdjacentElement(LogicalDirection.Forward) is Hyperlink forward)
            return forward;
        if (position.GetPointerContext(LogicalDirection.Backward) == TextPointerContext.ElementEnd &&
            position.GetAdjacentElement(LogicalDirection.Backward) is Hyperlink backward)
            return backward;
        return null;
    }

    internal void Unlink(Hyperlink link)
    {
        if (IsReadOnly || link == null) return;
        CommitTyping();
        Change(() =>
        {
            var container = link.Parent switch
            {
                Paragraph paragraph => paragraph.Inlines,
                Span span => span.Inlines,
                _ => null
            };
            if (container == null) return;
            foreach (var inline in link.Inlines.ToArray())
            {
                link.Inlines.Remove(inline);
                container.InsertBefore(link, inline);
            }
            container.Remove(link);
        }, preserveSelection: true);
    }

    private void Paste(object sender, DataObjectPastingEventArgs e)
    {
        var clipboard = e.SourceDataObject;
        if (e.IsDragDrop) return;
        if (clipboard.GetData(FormattedNoteClipboard, false) is string markdown)
        {
            Change(() => InsertFragment(Render(markdown)));
            e.CancelCommand();
            return;
        }
        var text = clipboard.GetData(DataFormats.UnicodeText) as string ?? clipboard.GetData(DataFormats.Text) as string;
        if (text == null) return;
        if (CanWrapSelectionAsLink(text, out var linkUri))
        {
            Change(() => WrapSelectionInLink(linkUri, text.Trim()));
            e.CancelCommand();
            return;
        }
        var plainText = e.FormatToApply == DataFormats.UnicodeText || e.FormatToApply == DataFormats.Text;
        var fragment = ReadFormattedPaste(text, allowIndentedCode: plainText);
        if (fragment == null) return;
        if (Selection.IsEmpty && CaretPosition.Paragraph is { } paragraph && FormatOf(paragraph) is not CodeBlockInfo &&
            CaretPosition.CompareTo(NoteLists.TextStart(paragraph)) == 0 && !NoteLists.IsEmpty(paragraph) &&
            fragment.Blocks.Count == 1 && fragment.Blocks.FirstBlock is Paragraph heading &&
            HeadingLevel(heading) is var level && level > 0 && NoteLists.IsEmpty(heading) &&
            text.All(character => character is '#' or ' ' or '\t'))
            Change(() => SetParagraphHeading([paragraph], level), preserveSelection: true);
        else
            Change(() => InsertFragment(fragment));
        e.CancelCommand();
    }

    private bool CanWrapSelectionAsLink(string text, out Uri uri)
    {
        uri = null;
        if (Selection.IsEmpty || Selection.Start.Paragraph is not { } paragraph ||
            paragraph != Selection.End.Paragraph || FormatOf(paragraph) is CodeBlockInfo ||
            ContainingHyperlink(Selection.Start) != null || ContainingHyperlink(Selection.End) != null ||
            NoteLists.InlineText(Selection.Start, Selection.End).Length == 0 ||
            !TryParseLinkUri(text, out uri))
            return false;

        for (var point = Selection.Start; point != null && point.CompareTo(Selection.End) < 0;
             point = point.GetNextContextPosition(LogicalDirection.Forward))
            if (point.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart &&
                point.GetAdjacentElement(LogicalDirection.Forward) is Hyperlink)
                return false;
        return true;
    }

    private void WrapSelectionInLink(Uri uri, string displayUrl)
    {
        var paragraph = Selection.Start.Paragraph;
        var inlineMarkdown = MarkdownWriter.WriteInlineSelection(paragraph, Selection);
        var rendered = Render(inlineMarkdown);
        var link = CreateHyperlink(uri, displayUrl);
        if (rendered.Blocks.FirstBlock is Paragraph source && source.Inlines.Count > 0)
        {
            foreach (var inline in source.Inlines.ToArray())
            {
                source.Inlines.Remove(inline);
                link.Inlines.Add(inline);
            }
        }
        else link.Inlines.Add(new Run(NoteLists.InlineText(Selection.Start, Selection.End)));
        Selection.Text = "";
        var span = new Span((Inline)null, CaretPosition);
        span.Inlines.Add(link);
        CaretPosition = link.ElementEnd.GetInsertionPosition(LogicalDirection.Forward);
    }

    private void InsertFragment(FlowDocument fragment)
    {
        if (!Selection.IsEmpty) Selection.Text = "";
        var caret = CaretPosition;
        if (caret.Paragraph == null)
        {
            // A WPF caret can sit at a table boundary without a paragraph.
            if (Document.Blocks.Count == 0)
            {
                var empty = new Paragraph();
                Document.Blocks.Add(empty);
                caret = empty.ContentStart;
            }
            else
                caret = caret.InsertParagraphBreak();
        }
        if (fragment.Blocks.Count == 1 && fragment.Blocks.FirstBlock is Paragraph source && FormatOf(source) == null)
        {
            InsertInlines(source, caret);
            return;
        }

        // WPF cannot split a paragraph at a position inside a hyperlink.
        if (ContainingHyperlink(caret) is { } link)
            caret = HyperlinkBoundary(caret, link);
        var paragraph = caret.Paragraph;
        var before = NoteLists.InlineText(paragraph.ContentStart, caret).Length > 0;
        var after = NoteLists.InlineText(caret, paragraph.ContentEnd).Length > 0;
        if (!after && paragraph.Parent is ListItem { Parent: List list } item && item.Blocks.FirstBlock == paragraph &&
            fragment.Blocks.Count == 1 && fragment.Blocks.FirstBlock is List pasted && NoteLists.KindOf(pasted) == NoteLists.KindOf(list))
        {
            var lastItem = item;
            foreach (var row in pasted.ListItems.ToArray())
            {
                pasted.ListItems.Remove(row);
                list.ListItems.InsertAfter(lastItem, row);
                lastItem = row;
            }
            if (!before && item.Blocks.Count == 1) list.ListItems.Remove(item);
            CaretPosition = lastItem.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            return;
        }
        var replace = !before && !after && FormatOf(paragraph) == null && NoteLists.TaskOf(paragraph) == null;
        var anchor = before && after ? caret.InsertParagraphBreak().Paragraph
            : before ? paragraph.NextBlock : paragraph;
        var blocks = NoteLists.BlocksOf(anchor ?? paragraph);
        Block last = null;
        foreach (var block in fragment.Blocks.ToArray())
        {
            fragment.Blocks.Remove(block);
            if (anchor == null) blocks.Add(block);
            else blocks.InsertBefore(anchor, block);
            last = block;
        }
        if (replace) blocks.Remove(paragraph);
        CaretPosition = IsDivider(last) ? last.ElementEnd : last.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
    }

    private void InsertInlines(Paragraph source, TextPointer caret)
    {
        if (ContainingHyperlink(caret) is { } link && HasHyperlink(source.Inlines))
            caret = HyperlinkBoundary(caret, link);
        var span = new Span((Inline)null, caret);
        foreach (var inline in source.Inlines.ToArray())
        {
            source.Inlines.Remove(inline);
            span.Inlines.Add(inline);
        }
        CaretPosition = span.ElementEnd.GetInsertionPosition(LogicalDirection.Forward);
    }

    private static Hyperlink ContainingHyperlink(TextPointer caret)
    {
        for (var inline = caret.Parent as Inline; inline != null; inline = inline.Parent as Inline)
            if (inline is Hyperlink link) return link;
        return null;
    }

    private static TextPointer HyperlinkBoundary(TextPointer caret, Hyperlink link)
        => caret.CompareTo(link.ContentStart.GetInsertionPosition(LogicalDirection.Forward)) <= 0
            ? link.ElementStart : link.ElementEnd;

    private static bool HasHyperlink(InlineCollection inlines)
        => inlines.Any(inline => inline is Hyperlink || inline is Span span && HasHyperlink(span.Inlines));

    private static TextPointer MoveBackByText(TextPointer point, int length)
    {
        while (length > 0 && point != null)
        {
            var runLength = point.GetTextRunLength(LogicalDirection.Backward);
            if (runLength >= length) return point.GetPositionAtOffset(-length, LogicalDirection.Backward);
            length -= runLength;
            point = point.GetNextContextPosition(LogicalDirection.Backward);
        }
        return point;
    }

    private void Change(Action action, bool preserveSelection = false, bool notifyEdited = true)
    {
        var selection = preserveSelection ? SaveSelection() : null;
        BeginChange();
        changeDepth++;
        try
        {
            action();
            if (changeDepth == 1)
            {
                selection ??= SaveSelection();
                RestoreOrphanedFolds();
                NoteLists.Normalize(Document);
            }
            if (selection != null) RestoreSelection(selection);
        }
        finally
        {
            EndChange();
            changeDepth--;
        }
        if (changeDepth == 0 && notifyEdited) DocumentEdited?.Invoke();
    }
}
