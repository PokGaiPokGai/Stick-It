using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using static StickyNotesDemo.MarkdownView;
using ListKind = StickyNotesDemo.NoteLists.Kind;

namespace StickyNotesDemo;

internal sealed partial class NoteEditor
{
    private bool runningNativeCommand;

    internal void ToggleHeading()
    {
        CommitTyping();
        var paragraphs = FormattableParagraphs();
        if (paragraphs.Length == 0) return;
        var level = paragraphs.All(p => HeadingLevel(p) > 0) ? 0 : 2;
        Change(() => SetParagraphHeading(paragraphs, level), preserveSelection: true);
    }

    internal void ToggleList(bool ordered) => ToggleListKind(ordered ? ListKind.Numbers : ListKind.Bullets);
    internal void ToggleTask() => ToggleListKind(ListKind.Tasks);

    private void ToggleListKind(ListKind kind)
    {
        CommitTyping();
        var paragraphs = FormattableParagraphs();
        if (paragraphs.Length == 0) return;
        var remove = paragraphs.All(p => p.Parent is ListItem { Parent: List list } && NoteLists.KindOf(list) == kind);
        Change(() => ApplyList(paragraphs, remove ? null : kind), preserveSelection: true);
    }

    private Paragraph[] FormattableParagraphs() => SelectedParagraphs()
        .Where(p => FormatOf(p) is not CodeBlockInfo).ToArray();

    private static void SetParagraphHeading(Paragraph[] paragraphs, int level)
    {
        ApplyList(paragraphs, null);
        foreach (var paragraph in paragraphs) SetHeading(paragraph, level);
    }

    private static void ApplyList(Paragraph[] paragraphs, ListKind? kind, int? startIndex = null)
    {
        if (kind != null)
            foreach (var paragraph in paragraphs)
                if (HeadingLevel(paragraph) > 0) SetHeading(paragraph, 0);

        // Move nested items first so selecting a parent and its children
        // still changes each selected row once.
        foreach (var group in ListGroups(paragraphs).Reverse())
            NoteLists.ChangeItems(group.Key, group.ToHashSet(), kind, startIndex);

        if (kind is { } applied)
            foreach (var paragraph in paragraphs)
                if (paragraph.Parent is not ListItem) NoteLists.Wrap(paragraph, applied, startIndex);
    }

    private static IEnumerable<IGrouping<List, ListItem>> ListGroups(IEnumerable<Paragraph> paragraphs)
        => SelectedItems(paragraphs).GroupBy(item => (List)item.Parent);

    private static IEnumerable<ListItem> SelectedItems(IEnumerable<Paragraph> paragraphs)
        => paragraphs.Select(p => p.Parent).OfType<ListItem>().Distinct();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (IsReadOnly || e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = e.KeyboardDevice.Modifiers;
        if (key == Key.Space && modifiers is ModifierKeys.None or ModifierKeys.Shift)
            typingPending = true;

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            switch (key)
            {
                case Key.Z: CommitTyping(); Redo(); break;
                case Key.V: PastePlainText(); break;
                default: return;
            }
        }
        else if (modifiers == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.Space: if (!HandleChineseImeToggle(e)) return; break;
                case Key.Z: CommitTyping(); Undo(); break;
                case Key.Y: CommitTyping(); Redo(); break;
                case Key.Enter:
                    CommitTyping();
                    if (CaretPosition.Paragraph is not { } code || FormatOf(code) is not CodeBlockInfo) return;
                    Change(() => ExitCodeBlock(code));
                    break;
                default: return;
            }
        }
        else if (modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down)
        {
            CommitTyping();
            if (!MoveCurrentLines(up: key == Key.Up)) return;
        }
        else if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            if (ContextMenu?.IsOpen == true) return;
            CommitTyping();
            ExitEditRequested?.Invoke();
        }
        else if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            if (!ChangeIndentation(modifiers == ModifierKeys.None)) return;
        }
        else if (key == Key.Enter && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            CommitTyping();
            if (!CanSplitSelection()) return;
            Change(() => InsertBreak(modifiers == ModifierKeys.Shift));
        }
        else return;

        e.Handled = true;
    }

    private void OnEditingCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (IsReadOnly || runningNativeCommand || e.Command is not RoutedCommand command) return;

        if (IsFormattingCommand(command) || MoveBeforeTask(command) || SelectToLineEnd(command))
        {
            e.Handled = true;
            return;
        }

        if (command == EditingCommands.TabForward || command == EditingCommands.TabBackward)
        {
            if (!ChangeIndentation(command == EditingCommands.TabForward || command == EditingCommands.IncreaseIndentation))
                return;
        }
        else if (command == EditingCommands.EnterParagraphBreak || command == EditingCommands.EnterLineBreak)
        {
            CommitTyping();
            if (!CanSplitSelection()) return;
            Change(() => InsertBreak(command == EditingCommands.EnterLineBreak));
        }
        else if (command == EditingCommands.Backspace || command == EditingCommands.Delete ||
                 command == EditingCommands.DeletePreviousWord || command == EditingCommands.DeleteNextWord ||
                 command == ApplicationCommands.Cut)
        {
            CommitTyping();
            Change(() => DeleteText(command, e.Parameter));
        }
        else if (command == ApplicationCommands.Paste)
        {
            CommitTyping();
            Change(() => RunNative(command, e.Parameter));
        }
        else return;

        e.Handled = true;
    }

    // WPF also registers shortcuts for internal formatting commands.
    private static bool IsFormattingCommand(RoutedCommand command) => command.OwnerType == typeof(EditingCommands) &&
        command.Name is nameof(EditingCommands.ToggleBold) or nameof(EditingCommands.ToggleItalic) or
            nameof(EditingCommands.ToggleUnderline) or nameof(EditingCommands.ToggleSubscript) or
            nameof(EditingCommands.ToggleSuperscript) or nameof(EditingCommands.ToggleBullets) or
            nameof(EditingCommands.ToggleNumbering) or nameof(EditingCommands.IncreaseFontSize) or
            nameof(EditingCommands.DecreaseFontSize) or nameof(EditingCommands.IncreaseIndentation) or
            nameof(EditingCommands.DecreaseIndentation) or nameof(EditingCommands.AlignLeft) or
            nameof(EditingCommands.AlignCenter) or nameof(EditingCommands.AlignRight) or
            nameof(EditingCommands.AlignJustify) or "ApplySingleSpace" or "ApplyOneAndAHalfSpace" or
            "ApplyDoubleSpace" or "RemoveListMarkers" or "CopyFormat" or "PasteFormat";

    private bool MoveBeforeTask(RoutedCommand command)
    {
        var extend = command == EditingCommands.SelectLeftByCharacter || command == EditingCommands.SelectLeftByWord;
        var word = command == EditingCommands.MoveLeftByWord || command == EditingCommands.SelectLeftByWord;
        if ((!extend && command != EditingCommands.MoveLeftByCharacter && !word) ||
            (!extend && !Selection.IsEmpty) || CaretPosition.Paragraph is not { } paragraph ||
            NoteLists.TaskOf(paragraph) is not { } marker || CaretPosition.CompareTo(NoteLists.TextStart(paragraph)) != 0)
            return false;

        // Skip the non-editable marker when moving left out of a task, so the
        // gutter protection does not trap navigation at the label start.
        var previous = marker.ElementStart.GetNextInsertionPosition(LogicalDirection.Backward);
        if (previous != null)
        {
            var anchor = IsBackwardSelection() ? Selection.End : Selection.Start;
            CaretPosition = previous;
            if (word) RunNative(EditingCommands.MoveLeftByWord);
            if (extend) Selection.Select(anchor, CaretPosition);
        }
        return true;
    }

    private bool SelectToLineEnd(RoutedCommand command)
    {
        if (command != EditingCommands.SelectToLineEnd || CaretPosition.Paragraph is not { } paragraph)
            return false;

        // WPF extends Shift+End from a paragraph start across the paragraph break,
        // which clears block formatting or merges the next line when deleted.
        var anchor = IsBackwardSelection() ? Selection.End : Selection.Start;
        var textStart = NoteLists.TextStart(paragraph);
        var lineEnd = paragraph.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        if (lineEnd == null || lineEnd.CompareTo(textStart) < 0) lineEnd = textStart;
        RunNative(command);
        if (CaretPosition.Paragraph != paragraph || CaretPosition.CompareTo(lineEnd) > 0)
            Selection.Select(anchor, lineEnd);
        return true;
    }

    private bool CanSplitSelection()
    {
        if (Selection.Start.Paragraph == null || Selection.End.Paragraph == null) return false;
        // Leave table-row creation and hyperlinks to the native editor.
        for (var element = Selection.Start.Parent as TextElement; element != null; element = element.Parent as TextElement)
            if (element is Hyperlink or TableCell) return false;
        return true;
    }

    private void InsertBreak(bool soft)
    {
        if (!soft && (TryInsertDivider() || TryStartCodeBlock())) return;
        if (!soft && Selection.IsEmpty && CaretPosition.Paragraph is { } marked && FormatOf(marked) is not CodeBlockInfo &&
            NoteLists.InlineText(CaretPosition, marked.ContentEnd).Length == 0 &&
            ReadHeadingMarker(marked, NoteLists.TextStart(marked)) is { } heading)
            ApplyBlockShortcut(marked, new TextRange(NoteLists.TextStart(marked), heading.End), false,
                () => SetParagraphHeading([marked], heading.Level));
        if (!Selection.IsEmpty) Selection.Text = "";
        var paragraph = CaretPosition.Paragraph;
        var start = NoteLists.TextStart(paragraph);
        if (CaretPosition.CompareTo(start) < 0) CaretPosition = start;

        if (FormatOf(paragraph) is CodeBlockInfo)
        {
            if (!soft && TrailingLineBreak(paragraph, CaretPosition) is { } trailing)
            {
                RemoveInline(trailing);
                ExitCodeBlock(paragraph);
                return;
            }
            CaretPosition = CaretPosition.InsertLineBreak();
            return;
        }
        if (soft)
        {
            CaretPosition = CaretPosition.InsertLineBreak();
            return;
        }

        var level = HeadingLevel(paragraph);
        var empty = NoteLists.IsEmpty(paragraph);
        if (paragraph.Parent is ListItem { Parent: List list } item && item.Blocks.FirstBlock == paragraph && empty)
        {
            OutdentItem(paragraph, item, list);
            return;
        }
        if (level > 0 && empty)
        {
            ResetEmptyHeading(paragraph);
            return;
        }
        if (paragraph.Parent is Section quote && IsQuote(quote) && empty)
        {
            ExitQuote(paragraph, quote);
            return;
        }

        var atStart = CaretPosition.CompareTo(start) <= 0;
        var atEnd = NoteLists.InlineText(CaretPosition, paragraph.ContentEnd).Length == 0;
        var task = NoteLists.TaskOf(paragraph);
        var next = CaretPosition.InsertParagraphBreak().Paragraph;
        if (task != null) NoteLists.ContinueTask(paragraph, next, task, atStart);
        if (level > 0)
        {
            SetHeading(paragraph, atStart ? 0 : level);
            SetHeading(next, atEnd ? 0 : level);
        }
        CaretPosition = NoteLists.TextStart(next);
        if (level > 0 && atEnd) ResetTypingStyle(next);
    }

    private static bool CanInsertDivider(Paragraph paragraph)
        => FormatOf(paragraph) == null && paragraph.Parent is FlowDocument or Section;

    private static TextPointer ReplaceDividerMarker(Paragraph paragraph)
    {
        var blocks = NoteLists.BlocksOf(paragraph);
        var divider = Divider();
        blocks.InsertBefore(paragraph, divider);
        // The Space shortcut can finish after the user has already typed text.
        if (NoteLists.InlineText(paragraph.ContentStart, paragraph.ContentEnd).Length > 0)
            return NoteLists.TextStart(paragraph);

        // WPF can insert the next paragraph when text is entered at this boundary.
        blocks.Remove(paragraph);
        return divider.ElementEnd;
    }

    private bool TryInsertDivider()
    {
        if (!Selection.IsEmpty || CaretPosition.Paragraph is not { } marker || !CanInsertDivider(marker) ||
            NoteLists.InlineText(marker.ContentStart, CaretPosition) != "---" ||
            NoteLists.InlineText(CaretPosition, marker.ContentEnd).Length != 0) return false;

        marker.Inlines.Clear();
        CaretPosition = ReplaceDividerMarker(marker);
        return true;
    }

    private bool TryStartCodeBlock()
    {
        if (!Selection.IsEmpty || CaretPosition.Paragraph is not { } marker || FormatOf(marker) != null ||
            NoteLists.InlineText(CaretPosition, marker.ContentEnd).Length != 0)
            return false;
        var text = NoteLists.InlineText(NoteLists.TextStart(marker), CaretPosition);
        if (!TryParseCodeFence(text, out var language)) return false;

        marker.Inlines.Clear();
        SetCodeBlock(marker, language);
        CaretPosition = marker.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        return true;
    }

    private static LineBreak TrailingLineBreak(Paragraph paragraph, TextPointer caret)
    {
        if (NoteLists.InlineText(caret, paragraph.ContentEnd).Length != 0) return null;
        for (var point = caret; point != null && point.CompareTo(paragraph.ContentStart) > 0;
             point = point.GetNextContextPosition(LogicalDirection.Backward))
        {
            var context = point.GetPointerContext(LogicalDirection.Backward);
            if (context == TextPointerContext.Text)
            {
                if (point.GetTextRunLength(LogicalDirection.Backward) > 0) return null;
            }
            else if (context == TextPointerContext.ElementEnd &&
                     point.GetAdjacentElement(LogicalDirection.Backward) is LineBreak lineBreak)
                return lineBreak;
        }
        return null;
    }

    private static void RemoveInline(Inline inline)
    {
        if (inline.Parent is Span span) span.Inlines.Remove(inline);
        else if (inline.Parent is Paragraph paragraph) paragraph.Inlines.Remove(inline);
    }

    private void ExitCodeBlock(Paragraph code)
    {
        var blocks = NoteLists.BlocksOf(code);
        var next = new Paragraph();
        blocks.InsertAfter(code, next);
        CaretPosition = next.ContentStart;
        ResetTypingStyle(next);
    }

    private void ExitQuote(Paragraph paragraph, Section quote)
    {
        var parentBlocks = NoteLists.BlocksOf(quote);
        if (quote.Blocks.Count == 1)
        {
            quote.Blocks.Remove(paragraph);
            parentBlocks.InsertBefore(quote, paragraph);
            parentBlocks.Remove(quote);
        }
        else if (quote.Blocks.FirstBlock == paragraph)
        {
            quote.Blocks.Remove(paragraph);
            parentBlocks.InsertBefore(quote, paragraph);
        }
        else if (quote.Blocks.LastBlock == paragraph)
        {
            quote.Blocks.Remove(paragraph);
            parentBlocks.InsertAfter(quote, paragraph);
        }
        else
        {
            var trailing = new List<Block>();
            for (var block = paragraph.NextBlock; block != null; block = block.NextBlock)
                trailing.Add(block);
            var afterQuote = Quote();
            foreach (var block in trailing)
            {
                quote.Blocks.Remove(block);
                afterQuote.Blocks.Add(block);
            }
            quote.Blocks.Remove(paragraph);
            parentBlocks.InsertAfter(quote, paragraph);
            parentBlocks.InsertAfter(paragraph, afterQuote);
        }
        CaretPosition = NoteLists.TextStart(paragraph);
    }

    private BlockUIContainer SelectedDivider()
    {
        BlockUIContainer found = null;
        for (var point = Selection.Start; point != null && point.CompareTo(Selection.End) < 0;
             point = point.GetNextContextPosition(LogicalDirection.Forward))
        {
            var context = point.GetPointerContext(LogicalDirection.Forward);
            if (context == TextPointerContext.Text && point.GetTextRunLength(LogicalDirection.Forward) > 0)
                return null;
            if (context == TextPointerContext.ElementStart &&
                point.GetAdjacentElement(LogicalDirection.Forward) is Block block)
            {
                if (block is BlockUIContainer container && IsDivider(container))
                {
                    if (found != null) return null;
                    found = container;
                }
                else return null;
            }
        }
        return found;
    }

    private void RemoveDivider(BlockUIContainer divider)
    {
        var blocks = NoteLists.BlocksOf(divider);
        var previous = divider.PreviousBlock;
        var next = divider.NextBlock;
        blocks.Remove(divider);
        if (next is Paragraph nextParagraph)
            CaretPosition = NoteLists.TextStart(nextParagraph);
        else if (previous is Paragraph previousParagraph)
            CaretPosition = previousParagraph.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        else if (next != null)
            CaretPosition = next.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        else if (previous != null)
            CaretPosition = previous.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        else
        {
            var empty = new Paragraph();
            blocks.Add(empty);
            CaretPosition = empty.ContentStart;
        }
    }

    private bool MoveCurrentLines(bool up)
    {
        var paragraphs = SelectedParagraphs().ToArray();
        if (paragraphs.Length == 0) return false;

        var items = NoteLists.OutermostItems(SelectedItems(paragraphs).ToArray());
        if (items.Length > 0 && paragraphs.All(p => p.Parent is ListItem))
        {
            var list = (List)items[0].Parent;
            if (items.Any(item => !ReferenceEquals(item.Parent, list))) return false;
            var first = items[0];
            var last = items[^1];
            var sibling = up ? first.PreviousListItem : last.NextListItem;
            if (sibling == null) return false;
            Change(() =>
            {
                list.ListItems.Remove(sibling);
                if (up) list.ListItems.InsertAfter(last, sibling);
                else list.ListItems.InsertBefore(first, sibling);
            }, preserveSelection: true);
            return true;
        }

        Block TopBlock(Paragraph p)
        {
            Block current = p;
            while (current.Parent is Block parent && parent is not Section) current = parent;
            return current;
        }
        var blocks = paragraphs.Select(TopBlock).Distinct().ToArray();
        var container = blocks[0].Parent;
        if (container is not (FlowDocument or Section) || blocks.Any(b => !ReferenceEquals(b.Parent, container)))
            return false;
        var firstBlock = blocks[0];
        var lastBlock = blocks[^1];
        if (lastBlock is Paragraph lastPara && IsHeadingFolded(lastPara) && lastPara.NextBlock is { } foldPlaceholder)
            lastBlock = foldPlaceholder;
        var neighbor = up ? firstBlock.PreviousBlock : lastBlock.NextBlock;
        if (neighbor == null) return false;

        var neighborBlocks = new List<Block> { neighbor };
        if (up && neighbor is BlockUIContainer { Tag: FoldedSection } && neighbor.PreviousBlock is { } headingBefore)
            neighborBlocks.Insert(0, headingBefore);
        else if (!up && neighbor is Paragraph neighborHeading && IsHeadingFolded(neighborHeading) && neighborHeading.NextBlock is { } neighborFold)
            neighborBlocks.Add(neighborFold);

        var collection = NoteLists.BlocksOf(firstBlock);
        Change(() =>
        {
            foreach (var b in neighborBlocks) collection.Remove(b);
            if (up)
            {
                var anchor = lastBlock;
                foreach (var b in neighborBlocks) { collection.InsertAfter(anchor, b); anchor = b; }
            }
            else
            {
                foreach (var b in neighborBlocks) collection.InsertBefore(firstBlock, b);
            }
        }, preserveSelection: true);
        return true;
    }

    private void DeleteText(RoutedCommand command, object parameter)
    {
        var backward = command == EditingCommands.Backspace || command == EditingCommands.DeletePreviousWord;
        if (!Selection.IsEmpty && command != ApplicationCommands.Cut && SelectedDivider() is { } selectedDivider)
        {
            RemoveDivider(selectedDivider);
            return;
        }
        if (Selection.IsEmpty && command != ApplicationCommands.Cut && ExpandFoldBeforeDeleting(backward)) return;
        if (Selection.IsEmpty && backward && CaretPosition.Parent is BlockUIContainer rule &&
            IsDivider(rule) && CaretPosition.CompareTo(rule.ContentEnd) == 0)
        {
            Selection.Select(rule.ElementStart, rule.ElementEnd);
            return;
        }

        var affected = SelectedParagraphs().ToArray();
        if (Selection.IsEmpty && CaretPosition.Paragraph is { } paragraph)
        {
            if (backward && CaretPosition.CompareTo(NoteLists.TextStart(paragraph)) <= 0)
            {
                if (HeadingLevel(paragraph) > 0)
                {
                    if (NoteLists.IsEmpty(paragraph)) ResetEmptyHeading(paragraph);
                    else SetHeading(paragraph, 0);
                    return;
                }
                if (FormatOf(paragraph) is CodeBlockInfo && NoteLists.IsEmpty(paragraph))
                {
                    ClearCodeBlock(paragraph);
                    ResetTypingStyle(paragraph);
                    return;
                }
                if (paragraph.Parent is ListItem { Parent: List list } item && item.Blocks.FirstBlock == paragraph)
                {
                    OutdentItem(paragraph, item, list);
                    return;
                }
                if (paragraph.Parent is Section quote && IsQuote(quote) &&
                    (quote.Blocks.FirstBlock == paragraph || NoteLists.IsEmpty(paragraph)))
                {
                    ExitQuote(paragraph, quote);
                    return;
                }
            }
            if (command != ApplicationCommands.Cut && paragraph.PreviousBlock is BlockUIContainer divider && IsDivider(divider) &&
                CaretPosition.CompareTo(NoteLists.TextStart(paragraph)) == 0)
            {
                if (FormatOf(paragraph) == null && NoteLists.InlineText(paragraph.ContentStart, paragraph.ContentEnd).Length == 0)
                {
                    var next = paragraph.NextBlock as Paragraph;
                    NoteLists.BlocksOf(paragraph).Remove(paragraph);
                    CaretPosition = next != null ? NoteLists.TextStart(next) : divider.ElementEnd;
                    return;
                }
                if (backward)
                {
                    Selection.Select(divider.ElementStart, divider.ElementEnd);
                    return;
                }
            }
            if (!backward && command != ApplicationCommands.Cut &&
                NoteLists.InlineText(CaretPosition, paragraph.ContentEnd).Length == 0 &&
                paragraph.NextBlock is BlockUIContainer nextDivider && IsDivider(nextDivider))
            {
                Selection.Select(nextDivider.ElementStart, nextDivider.ElementEnd);
                return;
            }
            if (!backward && NoteLists.TaskOf(paragraph) != null &&
                CaretPosition.CompareTo(NoteLists.TextStart(paragraph)) < 0)
                CaretPosition = NoteLists.TextStart(paragraph);
        }

        var (taskParagraph, taskMarks) = CaptureTaskMarksBeforeDelete(affected, command, backward);
        RunNative(command, parameter);
        foreach (var line in affected)
        {
            if (!IsAttached(line)) continue;
            if (line.Parent is ListItem { Parent: List list } item && item.Blocks.FirstBlock == line &&
                NoteLists.KindOf(list) == ListKind.Tasks)
                NoteLists.SetTask(line, true);
        }
        if (taskMarks is { } marks && IsAttached(taskParagraph) && Selection.IsEmpty &&
            CaretPosition.Paragraph == taskParagraph &&
            NoteLists.InlineText(taskParagraph.ContentStart, taskParagraph.ContentEnd).Length == 0)
        {
            var textStart = NoteLists.TextStart(taskParagraph);
            if (CaretPosition.CompareTo(textStart) < 0) CaretPosition = textStart;
            ApplyMarks(marks);
        }
    }

    private (Paragraph Paragraph, InlineStyle? Marks) CaptureTaskMarksBeforeDelete(
        Paragraph[] affected, RoutedCommand command, bool backward)
    {
        if (affected.Length != 1 || NoteLists.TaskOf(affected[0]) == null ||
            NoteLists.InlineText(affected[0].ContentStart, affected[0].ContentEnd).Length == 0)
            return (null, null);

        var paragraph = affected[0];
        if (!Selection.IsEmpty)
            return FormattingRanges().FirstOrDefault() is { } first ? (paragraph, ReadMarks(first)) : (null, null);
        if (!backward && command != ApplicationCommands.Cut &&
            CaretPosition.GetNextInsertionPosition(LogicalDirection.Forward) is { } next &&
            next.Paragraph == paragraph)
            return (paragraph, ReadMarks(new TextRange(CaretPosition, next)));
        return (null, null);
    }

    private void ResetEmptyHeading(Paragraph paragraph)
    {
        SetHeading(paragraph, 0);
        if (CaretPosition.Paragraph == paragraph) ResetTypingStyle(paragraph);
    }

    private void ResetTypingStyle(Paragraph paragraph)
    {
        Selection.ApplyPropertyValue(TextElement.FontSizeProperty, paragraph.FontSize);
        Selection.ApplyPropertyValue(TextElement.FontWeightProperty, paragraph.FontWeight);
        Selection.ApplyPropertyValue(TextElement.FontStyleProperty, paragraph.FontStyle);
        Selection.ApplyPropertyValue(TextElement.FontFamilyProperty, paragraph.FontFamily);
        Selection.ApplyPropertyValue(Inline.TextDecorationsProperty, new TextDecorationCollection());
        Selection.ApplyPropertyValue(TextElement.BackgroundProperty, Brushes.Transparent);
    }

    private bool ChangeIndentation(bool increase)
    {
        CommitTyping();
        var items = NoteLists.OutermostItems(SelectedItems(SelectedParagraphs()).ToArray());
        if (items.Length == 0) return false;
        if (increase)
        {
            Change(() => NoteLists.Indent(items), preserveSelection: true);
            return true;
        }
        Change(() =>
        {
            foreach (var group in items.GroupBy(item => (List)item.Parent).Reverse())
            {
                var list = group.Key;
                if (list.Parent is not ListItem)
                    NoteLists.ChangeItems(list, group.ToHashSet(), null);
                else
                {
                    var start = group.First().ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                    var end = group.Last().ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                    Selection.Select(start, end);
                    RunNative(EditingCommands.DecreaseIndentation);
                }
            }
        }, preserveSelection: true);
        return true;
    }

    private void OutdentItem(Paragraph paragraph, ListItem item, List list)
    {
        if (list.Parent is ListItem)
            RunNative(EditingCommands.DecreaseIndentation);
        else
            NoteLists.ChangeItems(list, [item], null);
        CaretPosition = NoteLists.TextStart(paragraph);
    }

    private void RunNative(RoutedCommand command, object parameter = null)
    {
        runningNativeCommand = true;
        try { command.Execute(parameter, this); }
        finally { runningNativeCommand = false; }
    }

    private sealed record Position(Paragraph Paragraph, int Offset, TextPointer Pointer)
    {
        internal static Position Save(TextPointer point)
        {
            var paragraph = point.Paragraph;
            var offset = paragraph == null ? 0 : Math.Max(0, NoteLists.TextStart(paragraph).GetOffsetToPosition(point));
            return new Position(paragraph, offset, point);
        }

        internal TextPointer Restore(NoteEditor editor)
        {
            if (Paragraph == null || !editor.IsAttached(Paragraph)) return Pointer;
            var start = NoteLists.TextStart(Paragraph);
            var length = start.GetOffsetToPosition(Paragraph.ContentEnd);
            return start.GetPositionAtOffset(Math.Min(Offset, length), Pointer.LogicalDirection);
        }
    }

    private sealed record SavedSelection(Position Start, Position End, bool Backward);
    private SavedSelection SaveSelection() => new(Position.Save(Selection.Start), Position.Save(Selection.End), IsBackwardSelection());
    private bool IsBackwardSelection() => !Selection.IsEmpty && CaretPosition.CompareTo(Selection.Start) <= 0;
    private void RestoreSelection(SavedSelection saved)
    {
        var start = saved.Start.Restore(this);
        var end = saved.End.Restore(this);
        if (start.CompareTo(Selection.Start) == 0 && end.CompareTo(Selection.End) == 0 && saved.Backward == IsBackwardSelection())
            return;
        if (saved.Backward) Selection.Select(end, start);
        else Selection.Select(start, end);
    }

    private bool IsAttached(Paragraph paragraph)
    {
        DependencyObject root = paragraph;
        while (root is TextElement element) root = element.Parent;
        return ReferenceEquals(root, Document);
    }
}
