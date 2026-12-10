using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Markdig.Extensions.TaskLists;

namespace StickyNotesDemo;

public static class MarkdownView
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists()
        .UseEmphasisExtras().UsePreciseSourceLocation().Build();
    private static readonly Regex BlankInlineMarkup = new(@"\A(?:\s|<br>|</?(?:strong|em|u|s)>)*\z", RegexOptions.NonBacktracking);
    private static readonly double[] HeadingSizes = [20, 17, 15.5, 14.5, 14, 13.5];
    private static readonly double[] HeadingLineHeights = [28, 25, 23, 22, 22, 21];
    internal const double BodyFontSize = 14;
    internal const double BodyLineHeight = 22;
    private static readonly DependencyProperty ParagraphFormatProperty = DependencyProperty.RegisterAttached(
        "ParagraphFormat", typeof(object), typeof(MarkdownView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));
    internal static readonly FontFamily BodyFont = new("Segoe UI, Microsoft YaHei UI");
    internal static readonly FontFamily CodeFont = new("Consolas, Microsoft YaHei UI");
    internal static readonly Brush BodyForeground = Freeze(new SolidColorBrush(Color.FromRgb(40, 40, 40)));
    internal static readonly Brush HeadingForeground = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 26)));
    private static readonly Brush SubtleHeadingForeground = Freeze(new SolidColorBrush(Color.FromRgb(82, 82, 82)));
    private static readonly Brush QuoteForeground = Freeze(new SolidColorBrush(Color.FromRgb(86, 86, 86)));
    private static readonly Brush LinkForeground = Freeze(new SolidColorBrush(Color.FromRgb(27, 94, 191)));
    internal static readonly Brush InlineCodeBackground = Freeze(new SolidColorBrush(Color.FromArgb(30, 0, 0, 0)));
    private static readonly Brush CodeBlockBackground = Freeze(new SolidColorBrush(Color.FromArgb(18, 0, 0, 0)));
    private static readonly Brush CodeBlockBorder = Freeze(new SolidColorBrush(Color.FromArgb(28, 0, 0, 0)));
    private static readonly Brush QuoteBorder = Freeze(new SolidColorBrush(Color.FromArgb(72, 0, 0, 0)));
    private static readonly Brush DividerBrush = Freeze(new SolidColorBrush(Color.FromArgb(36, 0, 0, 0)));
    private static readonly Brush TableBorder = Freeze(new SolidColorBrush(Color.FromArgb(44, 0, 0, 0)));
    private static readonly Brush TableHeaderBackground = Freeze(new SolidColorBrush(Color.FromArgb(14, 0, 0, 0)));
    internal static double HeadingSize(int level) => HeadingSizes[level - 1];
    internal static double InlineCodeSize(double baseSize) => Math.Round(baseSize * 13.0 / BodyFontSize, 1);

    private static SolidColorBrush Freeze(SolidColorBrush brush) { brush.Freeze(); return brush; }
    internal sealed record CodeBlockInfo(string Language);
    internal sealed record LinkInfo(string Url, bool IsImage);
    internal enum BlockStyle { Quote, Divider }

    [Flags]
    internal enum InlineStyle { None = 0, Bold = 1, Italic = 2, Underline = 4, Strike = 8, Code = 16 }

    public static FlowDocument Render(string markdown)
        => Render(Markdig.Markdown.Parse(markdown, Pipeline));

    internal static FlowDocument RenderFoldedContent(string markdown)
        => Render(Markdig.Markdown.Parse(markdown, Pipeline), removeLegacyDividerBlank: false);

    internal static bool IsBlankNote(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return true;
        // Check only the editor's break and inline format markers. Rendering
        // distinguishes actual whitespace from visible markup in indented code.
        return BlankInlineMarkup.IsMatch(markdown) && Render(markdown).Blocks.All(block =>
            block is Paragraph paragraph && FormatOf(paragraph) == null && paragraph.Inlines.All(inline =>
                inline is LineBreak || inline is Run run && string.IsNullOrWhiteSpace(run.Text)));
    }

    internal static FlowDocument ReadFormattedPaste(string text, bool allowIndentedCode)
    {
        var parsed = Markdig.Markdown.Parse(text, Pipeline);
        var formatted = parsed.Any(block => block switch
        {
            HeadingBlock or ListBlock or QuoteBlock or FencedCodeBlock or ThematicBreakBlock or Markdig.Extensions.Tables.Table => true,
            CodeBlock => allowIndentedCode,
            ParagraphBlock { Inline: { } content } => content.Any(inline =>
                inline is EmphasisInline or CodeInline or LinkInline or AutolinkInline ||
                inline is HtmlInline { Tag: "<strong>" or "<em>" or "<u>" or "<s>" or "<br>" }),
            HtmlBlock html => html.Lines.ToString().Trim() == "<br>",
            _ => false
        });
        return formatted ? Render(parsed) : null;
    }

    internal static (int Start, Paragraph Content)? ReadInlineShortcut(string text, bool codeOnly)
    {
        var parsed = Markdig.Markdown.Parse(text, Pipeline);
        if (parsed.Count != 1 || parsed[0] is not ParagraphBlock paragraph ||
            paragraph.Inline?.LastChild is not (EmphasisInline or CodeInline or LinkInline or AutolinkInline) ||
            paragraph.Inline.LastChild.Span.End != text.Length - 1)
            return null;

        var inline = paragraph.Inline.LastChild;
        if (codeOnly && inline is not CodeInline) return null;
        inline.Remove();
        var fragment = new ContainerInline();
        fragment.AppendChild(inline);
        return (inline.Span.Start, Paragraph(fragment));
    }

    private static FlowDocument Render(MarkdownDocument markdown, bool removeLegacyDividerBlank = true)
    {
        var document = new FlowDocument
        {
            FontFamily = BodyFont,
            FontSize = BodyFontSize,
            LineHeight = BodyLineHeight,
            LineStackingStrategy = LineStackingStrategy.MaxHeight,
            Foreground = BodyForeground,
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity
        };
        document.Resources.Add(typeof(Paragraph), NoteLists.ParagraphStyle);
        RenderBlocks(markdown, document.Blocks, removeLegacyDividerBlank);
        if (document.Blocks.Count == 0) document.Blocks.Add(Paragraph(null));
        NoteLists.Normalize(document);
        return document;
    }

    private static void RenderBlocks(ContainerBlock source, BlockCollection target, bool removeLegacyDividerBlank)
    {
        foreach (var block in source) target.Add(RenderBlock(block, removeLegacyDividerBlank));
        // Older versions stored the empty paragraph after a terminal divider as <br>.
        if (removeLegacyDividerBlank && target.LastBlock is Paragraph { PreviousBlock: { } previous } paragraph && IsDivider(previous) &&
            source[^1] is HtmlBlock html && html.Lines.ToString().Trim() == "<br>")
            target.Remove(paragraph);
    }

    internal static object FormatOf(Paragraph paragraph) => paragraph.GetValue(ParagraphFormatProperty);
    internal static int HeadingLevel(Paragraph paragraph) => FormatOf(paragraph) is int level ? level : 0;

    internal static void SetHeading(Paragraph paragraph, int level)
    {
        // Store the block role in the text tree so WPF undoes it along with
        // changes to the paragraph's font and text.
        if (level == 0)
        {
            paragraph.ClearValue(ParagraphFormatProperty);
            paragraph.ClearValue(TextElement.FontSizeProperty);
            paragraph.ClearValue(TextElement.FontWeightProperty);
            paragraph.ClearValue(System.Windows.Documents.Block.LineHeightProperty);
            paragraph.ClearValue(TextElement.ForegroundProperty);
        }
        else
        {
            paragraph.SetValue(ParagraphFormatProperty, level);
            paragraph.FontSize = HeadingSizes[level - 1];
            paragraph.FontWeight = FontWeights.SemiBold;
            paragraph.LineHeight = HeadingLineHeights[level - 1];
            paragraph.Foreground = level <= 4 ? HeadingForeground : SubtleHeadingForeground;
        }
        SyncInlineCodeSizes(paragraph.Inlines, level == 0 ? BodyFontSize : HeadingSizes[level - 1]);
    }

    private static void SyncInlineCodeSizes(InlineCollection inlines, double baseSize)
    {
        var codeSize = InlineCodeSize(baseSize);
        foreach (var inline in inlines)
        {
            if (inline is Run run)
            {
                if (run.FontFamily.Source == CodeFont.Source) run.FontSize = codeSize;
                else run.ClearValue(TextElement.FontSizeProperty);
            }
            else if (inline is Span span)
                SyncInlineCodeSizes(span.Inlines, baseSize);
        }
    }

    internal static void SetCodeBlock(Paragraph paragraph, string language)
    {
        paragraph.SetValue(ParagraphFormatProperty, new CodeBlockInfo(language ?? ""));
        paragraph.FontFamily = CodeFont;
        paragraph.FontSize = 12.5;
        paragraph.LineHeight = 19.5;
        paragraph.Background = CodeBlockBackground;
        paragraph.BorderBrush = CodeBlockBorder;
        paragraph.BorderThickness = new Thickness(1);
        paragraph.Padding = new Thickness(11, 8, 11, 8);
        paragraph.Margin = new Thickness(0, 4, 0, 10);
    }

    internal static void ClearCodeBlock(Paragraph paragraph)
    {
        paragraph.ClearValue(ParagraphFormatProperty);
        paragraph.ClearValue(TextElement.FontFamilyProperty);
        paragraph.ClearValue(TextElement.FontSizeProperty);
        paragraph.ClearValue(System.Windows.Documents.Block.LineHeightProperty);
        paragraph.ClearValue(TextElement.BackgroundProperty);
        paragraph.ClearValue(System.Windows.Documents.Block.BorderBrushProperty);
        paragraph.ClearValue(System.Windows.Documents.Block.BorderThicknessProperty);
        paragraph.ClearValue(System.Windows.Documents.Block.PaddingProperty);
        paragraph.ClearValue(System.Windows.Documents.Block.MarginProperty);
    }

    internal static bool IsQuote(Section section)
        => section.Tag is BlockStyle.Quote || section.BorderThickness.Left > 0;

    internal static bool TryParseLinkUri(string text, out Uri uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var candidate = text.Trim();
        if (candidate.Any(char.IsWhiteSpace)) return false;
        return Uri.TryCreate(candidate, UriKind.Absolute, out uri) &&
            uri.Scheme is "http" or "https" or "mailto";
    }

    internal static Hyperlink CreateHyperlink(Uri uri, string displayUrl = null)
        => new()
        {
            NavigateUri = uri,
            Foreground = LinkForeground,
            Tag = new LinkInfo(displayUrl ?? uri.OriginalString, false),
            ToolTip = displayUrl ?? uri.OriginalString
        };

    internal static Section Quote() => new()
    {
        Tag = BlockStyle.Quote, BorderBrush = QuoteBorder,
        BorderThickness = new Thickness(2.5, 0, 0, 0), Padding = new Thickness(11, 1, 2, 1),
        Foreground = QuoteForeground,
        Margin = new Thickness(0, 4, 0, 10)
    };

    internal static bool IsDivider(System.Windows.Documents.Block block)
        => block is BlockUIContainer { Tag: BlockStyle.Divider };

    internal static BlockUIContainer Divider() => new(new Border
    {
        Height = 1, Background = DividerBrush,
        IsHitTestVisible = false
    }) { Tag = BlockStyle.Divider, Margin = new Thickness(0, 8, 0, 8) };

    internal static InlineUIContainer TaskMarker(bool isChecked) => new(new CheckBox
    {
        IsChecked = isChecked, Focusable = false, Width = NoteLists.TaskWidth,
        // Keep the checkbox in the list gutter so paragraph decoration starts at the label.
        Margin = new Thickness(-(NoteLists.TaskWidth + NoteLists.TaskGap), 0, NoteLists.TaskGap, 0),
        ToolTip = "标记待办状态", VerticalAlignment = VerticalAlignment.Center
    }) { BaselineAlignment = BaselineAlignment.Center };

    private static System.Windows.Documents.Block RenderBlock(Markdig.Syntax.Block block, bool removeLegacyDividerBlank)
    {
        switch (block)
        {
            case HeadingBlock heading:
                var title = Paragraph(heading.Inline);
                SetHeading(title, heading.Level);
                return title;
            case ParagraphBlock paragraph: return Paragraph(paragraph.Inline);
            case CodeBlock code:
                var codeParagraph = new Paragraph(new Run(code.Lines.ToString()));
                SetCodeBlock(codeParagraph, code is FencedCodeBlock fenced ? fenced.Info : "");
                return codeParagraph;
            case QuoteBlock quote:
                var section = Quote();
                RenderBlocks(quote, section.Blocks, removeLegacyDividerBlank);
                return section;
            case ListBlock list:
                var items = NoteLists.Create(list.IsOrdered ? NoteLists.Kind.Numbers : NoteLists.Kind.Bullets);
                if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start) && start > 0) items.StartIndex = start;
                foreach (ListItemBlock item in list)
                {
                    var row = new ListItem();
                    foreach (var child in item) row.Blocks.Add(RenderBlock(child, removeLegacyDividerBlank));
                    items.ListItems.Add(row);
                }
                return items;
            case ThematicBreakBlock: return Divider();
            case Markdig.Extensions.Tables.Table table:
                var output = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
                var group = new TableRowGroup(); output.RowGroups.Add(group);
                foreach (Markdig.Extensions.Tables.TableRow row in table)
                {
                    var line = new System.Windows.Documents.TableRow(); group.Rows.Add(line);
                    foreach (Markdig.Extensions.Tables.TableCell cell in row)
                    {
                        var column = new System.Windows.Documents.TableCell
                        {
                            Padding = new Thickness(8, 5, 8, 5),
                            BorderBrush = TableBorder,
                            BorderThickness = new Thickness(0.75),
                            Background = row.IsHeader ? TableHeaderBackground : Brushes.Transparent,
                            FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal,
                            Foreground = row.IsHeader ? HeadingForeground : BodyForeground
                        };
                        foreach (var child in cell) column.Blocks.Add(RenderBlock(child, removeLegacyDividerBlank));
                        line.Cells.Add(column);
                    }
                }
                return output;
            case HtmlBlock html:
                var literal = html.Lines.ToString();
                return literal.Trim() == "<br>" ? Paragraph(null) : new Paragraph(new Run(literal));
            default:
                return new Paragraph();
        }
    }
    private static Paragraph Paragraph(ContainerInline inline)
    {
        var paragraph = new Paragraph();
        if (inline != null) AddInlines(paragraph.Inlines, inline);
        return paragraph;
    }
    internal static Run StyledRun(string text, InlineStyle style)
    {
        var run = new Run(text);
        if (style.HasFlag(InlineStyle.Bold)) run.FontWeight = FontWeights.Bold;
        if (style.HasFlag(InlineStyle.Italic)) run.FontStyle = FontStyles.Italic;
        var decorations = new TextDecorationCollection();
        if (style.HasFlag(InlineStyle.Underline)) decorations.Add(TextDecorations.Underline);
        if (style.HasFlag(InlineStyle.Strike)) decorations.Add(TextDecorations.Strikethrough);
        if (decorations.Count > 0) run.TextDecorations = decorations;
        if (style.HasFlag(InlineStyle.Code))
        {
            run.FontFamily = CodeFont;
            run.FontSize = InlineCodeSize(BodyFontSize);
            run.Background = InlineCodeBackground;
        }
        return run;
    }

    private static void AddInlines(InlineCollection target, ContainerInline container, InlineStyle style = InlineStyle.None)
    {
        var inlineTags = new Stack<(string Close, InlineStyle Before)>();
        var afterTask = false;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline text:
                    var value = text.Content.ToString();
                    if (afterTask && value.Length > 0 && value[0] is ' ' or '\t') value = value[1..];
                    afterTask = false;
                    if (value.Length > 0) target.Add(StyledRun(value, style));
                    break;
                case CodeInline code: target.Add(StyledRun(code.Content, style | InlineStyle.Code)); break;
                case LineBreakInline: target.Add(new LineBreak()); break;
                case EmphasisInline emphasis:
                    var mark = emphasis.DelimiterChar switch
                    {
                        '~' when emphasis.DelimiterCount >= 2 => InlineStyle.Strike,
                        '+' or '~' => InlineStyle.Underline,
                        '*' or '_' when emphasis.DelimiterCount >= 2 => InlineStyle.Bold,
                        '*' or '_' => InlineStyle.Italic,
                        _ => InlineStyle.None
                    };
                    AddInlines(target, emphasis, style | mark);
                    break;
                case TaskList task:
                    target.Add(TaskMarker(task.Checked));
                    afterTask = true;
                    break;
                case LinkInline link:
                    Span label;
                    if (!link.IsImage && TryParseLinkUri(link.Url, out var uri))
                        label = CreateHyperlink(uri, link.Url);
                    else
                        label = new Span { Tag = new LinkInfo(link.Url ?? "", link.IsImage) };
                    AddInlines(label.Inlines, link, style);
                    target.Add(label);
                    break;
                case HtmlEntityInline entity:
                    target.Add(StyledRun(entity.Transcoded.ToString(), style));
                    break;
                case HtmlInline html:
                    if (inlineTags.TryPeek(out var open) && html.Tag == open.Close)
                    {
                        style = inlineTags.Pop().Before;
                        break;
                    }
                    var tag = html.Tag switch
                    {
                        "<strong>" => ("</strong>", InlineStyle.Bold),
                        "<em>" => ("</em>", InlineStyle.Italic),
                        "<u>" => ("</u>", InlineStyle.Underline),
                        "<s>" => ("</s>", InlineStyle.Strike),
                        _ => ("", InlineStyle.None)
                    };
                    if (tag.Item2 != InlineStyle.None)
                    {
                        inlineTags.Push((tag.Item1, style));
                        style |= tag.Item2;
                    }
                    else if (html.Tag == "<br>") target.Add(new LineBreak());
                    else target.Add(StyledRun(html.Tag, style));
                    break;
                case AutolinkInline autolink:
                    var address = autolink.IsEmail ? "mailto:" + autolink.Url : autolink.Url;
                    if (TryParseLinkUri(address, out var linkUri))
                    {
                        var auto = CreateHyperlink(linkUri, address);
                        auto.Inlines.Add(StyledRun(autolink.Url, style));
                        target.Add(auto);
                    }
                    else target.Add(StyledRun(autolink.Url, style));
                    break;
                case ContainerInline child: AddInlines(target, child, style); break;
            }
        }
    }
}
