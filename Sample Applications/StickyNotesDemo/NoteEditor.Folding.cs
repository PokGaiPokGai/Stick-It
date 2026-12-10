using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using static StickyNotesDemo.MarkdownView;

namespace StickyNotesDemo;

internal sealed class FoldedSection
{
    // Keep immutable content in the undo history, including any child folds.
    private readonly (string Text, FoldedSection Child)[] parts;
    internal string Markdown { get; }

    internal FoldedSection(Block[] blocks)
    {
        var content = new List<(string, FoldedSection)>();
        var start = 0;
        for (var index = 0; index < blocks.Length; index++)
        {
            if (blocks[index] is not BlockUIContainer { Tag: FoldedSection child }) continue;
            if (index > start) content.Add((MarkdownWriter.WriteBlocks(blocks[start..index]), null));
            content.Add((null, child));
            start = index + 1;
        }
        if (start < blocks.Length) content.Add((MarkdownWriter.WriteBlocks(blocks[start..]), null));
        parts = content.ToArray();
        Markdown = string.Join("\n\n", parts.Select(part => part.Text ?? part.Child.Markdown));
    }

    internal void CollectFoldedIndices(List<int> folded, ref int headingIndex)
    {
        for (var i = 0; i < parts.Length; i++)
        {
            var (text, child) = parts[i];
            if (child != null)
            {
                if (headingIndex > 0) folded.Add(headingIndex - 1);
                child.CollectFoldedIndices(folded, ref headingIndex);
                continue;
            }
            var document = RenderFoldedContent(text);
            foreach (var block in document.Blocks)
                if (block is Paragraph paragraph && HeadingLevel(paragraph) > 0)
                    headingIndex++;
        }
    }

    internal BlockUIContainer Placeholder() => new(new Border { Height = 0, IsHitTestVisible = false })
    {
        Tag = this,
        Margin = new Thickness(0)
    };

    internal void Restore(BlockCollection target, Block placeholder)
    {
        foreach (var (text, child) in parts)
        {
            if (child != null)
            {
                target.InsertBefore(placeholder, child.Placeholder());
                continue;
            }
            var document = RenderFoldedContent(text);
            foreach (var block in document.Blocks.ToArray())
            {
                document.Blocks.Remove(block);
                target.InsertBefore(placeholder, block);
            }
        }
        target.Remove(placeholder);
    }
}

internal sealed partial class NoteEditor
{
    internal IEnumerable<FoldedSection> FoldedSections => Document.Blocks.OfType<BlockUIContainer>()
        .Select(block => block.Tag).OfType<FoldedSection>();

    internal FlowDocument CompleteDocument => FoldedSections.Any()
        ? RenderFoldedContent(Markdown) : Document;

    internal IEnumerable<Paragraph> FoldableHeadings => Document.Blocks.OfType<Paragraph>()
        .Where(heading => HeadingLevel(heading) > 0 && heading.NextBlock is { } next && !EndsSection(next, HeadingLevel(heading)));

    internal static bool IsHeadingFolded(Paragraph heading) => heading.NextBlock is BlockUIContainer { Tag: FoldedSection };

    internal int[] GetFoldedHeadingIndices()
    {
        if (!FoldedSections.Any()) return null;
        var folded = new List<int>();
        var headingIndex = 0;
        foreach (var block in Document.Blocks)
        {
            if (block is Paragraph paragraph && HeadingLevel(paragraph) > 0)
                headingIndex++;
            else if (block is BlockUIContainer { Tag: FoldedSection section })
            {
                if (headingIndex > 0) folded.Add(headingIndex - 1);
                section.CollectFoldedIndices(folded, ref headingIndex);
            }
        }
        return folded.Count == 0 ? null : folded.ToArray();
    }

    internal void RestoreFoldedHeadings(int[] indices)
    {
        if (indices == null || indices.Length == 0) return;
        var headings = Document.Blocks.OfType<Paragraph>().Where(p => HeadingLevel(p) > 0).ToArray();
        changeDepth++;
        try
        {
            foreach (var index in indices.Distinct().OrderByDescending(i => i))
            {
                if (index < 0 || index >= headings.Length) continue;
                var heading = headings[index];
                if (heading.Parent != Document || IsHeadingFolded(heading)) continue;
                var contents = new List<Block>();
                for (var block = heading.NextBlock; block != null && !EndsSection(block, HeadingLevel(heading)); block = block.NextBlock)
                    contents.Add(block);
                if (contents.Count == 0) continue;
                var part = new FoldedSection(contents.ToArray());
                Document.Blocks.InsertAfter(heading, part.Placeholder());
                foreach (var block in contents) Document.Blocks.Remove(block);
            }
        }
        finally { changeDepth--; }
    }

    private static bool EndsSection(Block block, int level)
        => block is Paragraph next && HeadingLevel(next) is var nextLevel && nextLevel > 0 && nextLevel <= level;

    internal void ToggleHeadingFold(Paragraph heading)
    {
        CommitTyping();
        if (heading.Parent != Document || HeadingLevel(heading) is not (>= 1 and <= 6)) return;
        if (heading.NextBlock is BlockUIContainer { Tag: FoldedSection folded } placeholder)
        {
            Change(() => folded.Restore(Document.Blocks, placeholder), preserveSelection: true, notifyEdited: false);
            return;
        }

        var contents = new List<Block>();
        for (var block = heading.NextBlock; block != null && !EndsSection(block, HeadingLevel(heading)); block = block.NextBlock)
            contents.Add(block);
        if (contents.Count == 0) return;

        var part = new FoldedSection(contents.ToArray());
        var selectionOverlaps = Selection.End.CompareTo(contents[0].ElementStart) >= 0 &&
            Selection.Start.CompareTo(contents[^1].ElementEnd) <= 0;
        Change(() =>
        {
            if (selectionOverlaps) CaretPosition = heading.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
            Document.Blocks.InsertAfter(heading, part.Placeholder());
            foreach (var block in contents) Document.Blocks.Remove(block);
        }, preserveSelection: !selectionOverlaps, notifyEdited: false);
    }

    private IEnumerable<BlockUIContainer> OrphanedFolds() => Document.Blocks.OfType<BlockUIContainer>()
        .Where(block => block.Tag is FoldedSection &&
            (block.PreviousBlock is not Paragraph heading || HeadingLevel(heading) == 0));

    // Editing a heading into body text can leave its fold without an anchor.
    private void RestoreOrphanedFolds()
    {
        foreach (var placement in OrphanedFolds().ToArray())
            ((FoldedSection)placement.Tag).Restore(Document.Blocks, placement);
    }

    private bool ExpandFoldBeforeDeleting(bool backward)
    {
        var caret = CaretPosition;
        var target = caret.Parent as BlockUIContainer;
        if (target == null && caret.Paragraph is { } paragraph)
        {
            if (backward && caret.CompareTo(NoteLists.TextStart(paragraph)) <= 0)
                target = paragraph.PreviousBlock as BlockUIContainer;
            else if (!backward && NoteLists.InlineText(caret, paragraph.ContentEnd).Length == 0)
                target = paragraph.NextBlock as BlockUIContainer;
        }
        if (target?.Tag is not FoldedSection folded) return false;
        folded.Restore(Document.Blocks, target);
        return true;
    }
}
