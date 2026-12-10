using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using StickyNotesDemo;

internal static partial class Checks
{
    private const ModifierKeys ControlShift = ModifierKeys.Control | ModifierKeys.Shift;

    private static void TestEditorBlocks(string temp, string output)
    {
        TestDividerTyping();
        TestHeadingFolding();
        TestHeadingPrefixOnExistingText();
        TestPreserveFormatWhenEmptyingLine();
        TestEditorUxEnhancements(temp);
        var note = new EditorSession("## 字");
        note.End(note.Body());
        note.Key(Key.Back);
        Assert(note.Body().FontSize == 22 && note.Markdown == "## ", "Backspace on the last heading character keeps the heading format");
        note.Key(Key.Back);
        Assert(note.Body().FontSize == 14 && note.Markdown == "", "a second Backspace on an empty heading returns to body text");
        note.Key(Key.Z, ModifierKeys.Control);
        Assert(note.Body().FontSize == 22 && note.Markdown == "## ", "undo restores the empty heading");
        note.Key(Key.Z, ModifierKeys.Control);
        Assert(note.Body().FontSize == 22 && note.Markdown == "## 字",
               $"undo restores heading content and its block format together (size={note.Body().FontSize}, saved={note.Markdown}, text={note.Window.PlainText})");
        note.Key(Key.Z, ControlShift);
        note.Key(Key.Z, ControlShift);
        note.Type("新文字");
        Assert(note.Markdown == "新文字" && note.Body().Inlines.FirstInline.FontSize == 14,
               "typing after redo inherits body formatting");

        note = new EditorSession("正文\n\n### 标题");
        note.Start(note.Body(1));
        note.Key(Key.Back);
        Assert(note.Markdown == "正文\n\n标题" && note.Editor.CaretPosition.Paragraph == note.Body(1),
               "Backspace at a nonempty heading start drops the heading and preserves both paragraphs");
        note.ToggleFormat("标题");
        Assert(note.Markdown == "正文\n\n## 标题", "the heading button applies to the current paragraph");
        note.Editor.Undo();
        Assert(note.Markdown == "正文\n\n标题", "undo restores heading format without a text change");
        note.Editor.Redo();
        note.Select(note.Body(1), note.Body(1));
        note.Key(Key.Delete);
        Assert(note.Markdown == "正文\n\n## ", "deleting the selected heading text keeps the heading");
        note.Type("重写");
        Assert(note.Markdown == "正文\n\n## 重写", "typing after clearing a heading continues as a heading");

        note = new EditorSession("## 标题");
        note.End(note.Body());
        note.Key(Key.Enter);
        note.Type("正文");
        Assert(note.Markdown == "## 标题\n\n正文" && note.Body(1).FontSize == 14,
               "Enter at heading end begins a body paragraph");
        note = new EditorSession("## 标题");
        note.Start(note.Body());
        note.Key(Key.Enter);
        Assert(note.Markdown == "<br>\n\n## 标题" && note.Editor.CaretPosition.Paragraph == note.Body(1),
               "Enter at heading start inserts body space and keeps the title");
        note = new EditorSession("## 左右");
        note.Editor.CaretPosition = note.Body().Inlines.FirstInline.ContentStart.GetPositionAtOffset(1);
        note.Key(Key.Enter);
        Assert(note.Markdown == "## 左\n\n## 右", "Enter within a heading keeps the format of both fragments");
        note = new EditorSession("");
        note.Type("##", drain: false);
        note.Key(Key.Space);
        note.Key(Key.Enter);
        note.Type("正文");
        Assert(note.Markdown == "正文", "Enter on an empty heading resets the current line");
        note = new EditorSession("");
        note.Type("##", drain: false);
        note.Key(Key.Space, drain: false);
        note.Type("快速输入", drain: false);
        note.Key(Key.Enter);
        Assert(note.Markdown == "## 快速输入\n\n<br>", $"queued typing, Markdown conversion and Enter retain input order ({note.Markdown.Replace("\n", "|")})");

        note = new EditorSession("格式");
        note.Select(note.Body(), note.Body());
        note.ToggleFormat("粗体");
        note.ToggleFormat("斜体");
        note.ToggleFormat("删除线");
        note.ToggleFormat("下划线");
        Assert(note.Markdown == "<s><u><em><strong>格式</strong></em></u></s>",
               "inline format buttons combine bold, italic, strike and underline");

        note = new EditorSession("- 第一项\n- 第二项\n- 第三项");
        var second = note.Row(0, 1);
        note.Select(second, note.Row(0, 2), excludeEnd: true);
        note.ToggleFormat("编号");
        Assert(note.Markdown == "- 第一项\n\n1. 第二项\n\n- 第三项" &&
               note.Editor.Selection.Start.Paragraph == second &&
               note.Editor.Selection.End.Paragraph == note.Row(2),
               "numbering applies only to selected rows and keeps the selection");
        note.Editor.Undo();
        Assert(note.Markdown == "- 第一项\n- 第二项\n- 第三项", "one undo restores the original list and its markers");
        note.Editor.Redo();
        Assert(note.Markdown.Contains("1. 第二项", StringComparison.Ordinal), "redo reapplies the row conversion");

        note = new EditorSession("- 父项\n- 子项甲\n- 子项乙\n- 下一项");
        note.Start(note.Row(0));
        note.Key(Key.Tab);
        Assert(note.List(0).ListItems.Count == 4, "Tab on the first item keeps list structure");
        note.Select(note.Row(0, 1), note.Row(0, 2));
        note.Key(Key.Tab);
        var nested = note.List(0).ListItems.FirstListItem.Blocks.LastBlock as List;
        Assert(nested?.ListItems.Count == 2 && note.List(0).ListItems.Count == 2, "Tab indents a multi-row selection");
        var reopened = new EditorSession(note.Markdown);
        Assert(reopened.List(0).ListItems.FirstListItem.Blocks.LastBlock is List savedList && savedList.ListItems.Count == 2,
               "nested Markdown list structure survives reopening");
        note.Key(Key.Tab, ModifierKeys.Shift);
        Assert(note.List(0).ListItems.Count == 4, "Shift+Tab lifts the selected rows one level");

        note = new EditorSession("- 父项\n- [x] 待办子项\n- 普通子项");
        note.Select(note.Row(1), note.Row(2));
        note.Key(Key.Tab);
        var parent = note.List(0).ListItems.FirstListItem;
        Assert(note.Editor.Document.Blocks.Count == 1 && parent.Blocks.OfType<List>().Count() == 2 &&
               parent.Blocks.OfType<List>().First().MarkerStyle == TextMarkerStyle.None &&
               note.Markdown.Contains("- [x] 待办子项", StringComparison.Ordinal),
               "indent moves adjacent tasks and bullets to the same level under the previous row");
        note.Key(Key.Tab, ModifierKeys.Shift);
        Assert(note.Markdown == "- 父项\n\n- [x] 待办子项\n\n- 普通子项",
               "outdent restores a mixed selection without changing order or task state");

        note = new EditorSession("- 父项\n  - 子项");
        var child = (Paragraph)((List)note.List(0).ListItems.FirstListItem.Blocks.LastBlock).ListItems.FirstListItem.Blocks.FirstBlock;
        note.Start(child);
        note.Key(Key.Back);
        Assert(note.Markdown == "- 父项\n- 子项", "Backspace at a nested item start lifts it one level");

        note = new EditorSession("3. 初始");
        note.End(note.Row(0));
        note.Key(Key.Enter);
        note.Type("续写");
        Assert(note.Markdown == "3. 初始\n4. 续写", "Enter continues numbering from the original start");
        note.Key(Key.Enter, ModifierKeys.Shift);
        note.Type("同项换行");
        Assert(note.List(0).ListItems.Count == 2 && note.Markdown.Contains("4. 续写<br>同项换行", StringComparison.Ordinal),
               "Shift+Enter inserts a line break within the item");
        note.Key(Key.Enter);
        note.Key(Key.Enter);
        note.Type("正文");
        Assert(note.Markdown == "3. 初始\n4. 续写<br>同项换行\n\n正文",
               $"Enter on an empty root item exits the list ({note.Markdown.Replace("\n", "|")})");

        note = new EditorSession("3. 一组\n\n7) 另一组");
        note.End(note.Row(1));
        note.Key(Key.Enter);
        note.Type("续写");
        reopened = new EditorSession(note.Markdown);
        Assert(reopened.List(0).StartIndex == 3 && reopened.List(1).StartIndex == 7 &&
               reopened.List(1).ListItems.Count == 2, "separate ordered starts survive Markdown storage");

        note = new EditorSession("");
        note.Type("5.", drain: false);
        note.Key(Key.Space, drain: false);
        note.Type("键盘编号");
        note.End(note.Row(0));
        note.Key(Key.Enter);
        var numberedPaste = new DataObject(DataFormats.UnicodeText, "1. 粘贴甲\n2. 粘贴乙");
        var pasteEvent = new DataObjectPastingEventArgs(numberedPaste, false, DataFormats.UnicodeText);
        note.Editor.RaiseEvent(pasteEvent);
        Assert(pasteEvent.CommandCancelled && note.Markdown == "5. 键盘编号\n6. 粘贴甲\n7. 粘贴乙",
               "pasting a list into an empty item continues the existing numbering");

        note = new EditorSession("");
        note.Type("-", drain: false);
        note.Key(Key.Space);
        note.Type("[x]", drain: false);
        note.Key(Key.Space, drain: false);
        note.Type("键盘待办");
        Assert(note.Markdown == "- [x] 键盘待办" && note.List(0).MarkerStyle == TextMarkerStyle.None,
               "typing a Markdown task inside a bullet creates one checked marker");

        note = new EditorSession("- [x] 完成\n- [ ] 后续");
        note.End(note.Row(0));
        note.Key(Key.Enter);
        note.Type("续写");
        Assert(note.Markdown == "- [x] 完成\n- [ ] 续写\n- [ ] 后续",
               "Enter continues a checked task with a fresh unchecked task");
        note.Start(note.Row(0, 1));
        note.Key(Key.Back);
        Assert(note.Markdown == "- [x] 完成\n\n续写\n\n- [ ] 后续",
               "Backspace at task text start removes the marker without deleting content");
        note.Start(note.Body(1));
        note.ToggleFormat("待办");
        Assert(note.Markdown == "- [x] 完成\n- [ ] 续写\n- [ ] 后续", "the task button joins adjacent tasks and preserves checked states");

        note = new EditorSession("- [x] 完成");
        note.Start(note.Row(0));
        note.Key(Key.Enter);
        Assert(note.Markdown == "- [ ] <br>\n- [x] 完成" && note.Editor.CaretPosition.Paragraph == note.Row(0, 1),
               "Enter at a checked task's start leaves its status with the text");
        reopened = new EditorSession(note.Markdown);
        Assert(reopened.List(0).ListItems.Count == 2 && reopened.Row(0).Inlines.FirstInline is InlineUIContainer { Child: CheckBox { IsChecked: false } },
               "empty task survives saving and reopening");
        reopened.Start(reopened.Row(0));
        reopened.Key(Key.Enter);
        Assert(reopened.Markdown == "<br>\n\n- [x] 完成", "Enter on an empty reopened task exits the list cleanly");

        note = new EditorSession("- [x] 甲乙\n- [ ] 丙丁");
        note.Editor.Selection.Select(note.Row(0).Inlines.OfType<Run>().Single().ContentStart.GetPositionAtOffset(1),
                                     note.Row(0, 1).Inlines.OfType<Run>().Single().ContentStart.GetPositionAtOffset(1));
        note.Key(Key.Back);
        Assert(note.Markdown == "- [x] 甲丁" &&
               note.Row(0).Inlines.OfType<InlineUIContainer>().Count() == 1, "deleting across tasks leaves one checkbox and preserves the leading state");

        note = new EditorSession("- 数值恢复默认值\n- 检查曲线面板状态\n- 检查 UI 逻辑\n- [x] 保存设计参考");
        note.End(note.Row(1));
        note.Key(Key.Enter);
        note.Type("通过底栏创建的项目");
        note.ToggleFormat("项目符号");
        Assert(note.Markdown.EndsWith("- 通过底栏创建的项目", StringComparison.Ordinal), "the bullet button can change one task back to a bullet");
        note.Key(Key.Enter);
        note.Type("新一项");
        var screenshot = Path.Combine(output, "list-editing-preview.png");
        Render((FrameworkElement)note.Window.Content, 320, 320, screenshot);
        var rows = new[] { note.Row(0, 0), note.Row(0, 1), note.Row(0, 2), note.Row(1), note.Row(2), note.Row(2, 1) };
        var rects = rows.Select(row => row.Inlines.OfType<Run>().First().ContentStart.GetCharacterRect(LogicalDirection.Forward)).ToArray();
        var bulletRects = rects.Where((_, index) => index != 3).ToArray();
        Assert(rects.All(rect => !rect.IsEmpty) && bulletRects.Max(rect => rect.Left) - bulletRects.Min(rect => rect.Left) <= 1 &&
               bulletRects[0].Left < rects[3].Left,
               "imported and newly created bullets align with a smaller inset than task checkboxes");
        var spacing = rects.Zip(rects.Skip(1), (first, next) => next.Top - first.Top).ToArray();
        Assert(spacing.Min() > 0 && spacing.Max() - spacing.Min() <= 2,
               "rendered list spacing is consistent across marker types");
        Assert(note.List(1).MarkerStyle == TextMarkerStyle.None, "task marker is rendered without a second bullet");
        var store = new NoteStore(Path.Combine(temp, "editor"));
        store.Save([note.Window.Data]);
        reopened = new EditorSession(store.Load().Single().Markdown);
        Assert(reopened.Markdown == note.Markdown && reopened.List(2).ListItems.Count == 2,
               "the edited list and checked task round-trip through the note store");
    }

    private static void TestEditorUxEnhancements(string temp)
    {
        // Code block: fenced language shortcut on Enter, double-Enter exit, Ctrl+Enter exit, empty Backspace clear.
        var note = new EditorSession("");
        try
        {
            note.Type("```cs");
            note.Key(Key.Enter);
            note.Type("var x = 1;");
            Assert(note.Markdown == "```cs\nvar x = 1;\n```", "typing ```lang and Enter starts a fenced code block");
            note.Key(Key.Enter);
            note.Key(Key.Enter);
            note.Type("块后正文");
            Assert(note.Markdown == "```cs\nvar x = 1;\n```\n\n块后正文",
                $"double Enter at the end of a code block exits cleanly to body text (actual={note.Markdown.Replace("\n", "\\n")})");
            note.Key(Key.Z, ModifierKeys.Control);
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(note.Markdown.StartsWith("```cs\nvar x = 1;", StringComparison.Ordinal),
                "undo reverses the code block exit");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("```txt\nline1\nline2\n```");
        try
        {
            note.Start(note.Body());
            note.Key(Key.Enter, ModifierKeys.Control);
            note.Type("下方");
            Assert(note.Markdown == "```txt\nline1\nline2\n```\n\n下方",
                "Ctrl+Enter exits a code block from anywhere inside it");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("```txt\n```");
        try
        {
            note.Start(note.Body());
            note.Key(Key.Back);
            note.Type("普通");
            Assert(note.Markdown == "普通" && MarkdownView.FormatOf(note.Body()) == null,
                "Backspace at the start of an empty code block converts it back to body text");
        }
        finally { note.Window.DisposeWindow(); }

        // Quote: Enter on empty line and Backspace at start exit the quote cleanly.
        note = new EditorSession("> 第一段");
        try
        {
            note.End((Paragraph)((Section)note.Editor.Document.Blocks.FirstBlock).Blocks.FirstBlock);
            note.Key(Key.Enter);
            note.Key(Key.Enter);
            note.Type("引用外");
            Assert(note.Markdown == "> 第一段\n\n引用外",
                $"Enter on an empty quote line exits the quote (actual={note.Markdown.Replace("\n", "\\n")})");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("> 引用正文");
        try
        {
            var quoted = (Paragraph)((Section)note.Editor.Document.Blocks.FirstBlock).Blocks.FirstBlock;
            note.Start(quoted);
            note.Key(Key.Back);
            Assert(note.Markdown == "引用正文" && note.Editor.Document.Blocks.FirstBlock is Paragraph,
                "Backspace at the start of a quote unwraps it to body text while keeping its content");
        }
        finally { note.Window.DisposeWindow(); }

        // Divider: 1st Backspace selects divider, 2nd Backspace deletes it.
        note = new EditorSession("上段\n\n---\n\n下段");
        try
        {
            note.Start(note.Body(2));
            note.Key(Key.Back);
            Assert(note.Markdown == "上段\n\n---\n\n下段", "first Backspace beside a divider selects it without deleting");
            note.Key(Key.Back);
            Assert(note.Markdown == "上段\n\n下段", "second Backspace deletes the selected divider");
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(note.Markdown == "上段\n\n---\n\n下段", "undo restores the deleted divider");
        }
        finally { note.Window.DisposeWindow(); }

        // Plain-text paste (Ctrl+Shift+V) skips Markdown conversion.
        note = new EditorSession("前文");
        try
        {
            note.End(note.Body());
            ((NoteEditor)note.Editor).PastePlainText("\n## **字面**\n- 原样");
            Assert(note.Window.PlainText == "前文\r\n## **字面**\r\n- 原样" &&
                   note.Editor.Document.Blocks.Count == 3 &&
                   note.Editor.Document.Blocks.OfType<Paragraph>().All(p => MarkdownView.HeadingLevel(p) == 0),
                $"plain-text paste inserts raw Markdown characters without formatting them (actual={note.Window.PlainText.Replace("\r\n", "|")})");
        }
        finally { note.Window.DisposeWindow(); }

        // Pasting a URL onto selected text turns it into a hyperlink and Unlink removes only the link wrapper.
        note = new EditorSession("请点击 **这里** 查看");
        try
        {
            var boldRun = note.Body().Inlines.OfType<Run>().Single(r => r.Text == "这里");
            note.Editor.Selection.Select(boldRun.ContentStart, boldRun.ContentEnd);
            var urlData = new DataObject(DataFormats.UnicodeText, "https://example.com/docs");
            var pasteArgs = new DataObjectPastingEventArgs(urlData, false, DataFormats.UnicodeText);
            note.Editor.RaiseEvent(pasteArgs);
            Assert(pasteArgs.CommandCancelled &&
                   note.Markdown == "请点击 [<strong>这里</strong>](<https://example.com/docs>) 查看",
                $"pasting a URL over selected text turns it into a formatted hyperlink (actual={note.Markdown})");
            var link = note.Body().Inlines.OfType<Span>().SelectMany(s => s.Inlines).OfType<Hyperlink>().FirstOrDefault()
                       ?? note.Body().Inlines.OfType<Hyperlink>().First();
            Assert(Equals(link.ToolTip, "https://example.com/docs"), "created hyperlinks show their URL in a tooltip");
            note.Editor.CaretPosition = link.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            Assert(ReferenceEquals(((NoteEditor)note.Editor).HyperlinkAtCaret(), link), "HyperlinkAtCaret finds the active link");
            ((NoteEditor)note.Editor).Unlink(link);
            Assert(note.Markdown == "请点击 <strong>这里</strong> 查看", "Unlink removes the hyperlink while keeping formatted text");
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(note.Markdown == "请点击 [<strong>这里</strong>](<https://example.com/docs>) 查看", "undo restores the unlinked hyperlink");
        }
        finally { note.Window.DisposeWindow(); }

        // Alt+Up / Alt+Down reorders list items and paragraphs (including folded headings).
        note = new EditorSession("- [ ] 第一\n- [x] 第二\n- [ ] 第三");
        try
        {
            note.End(note.Row(0, 1));
            note.Key(Key.Up, ModifierKeys.Alt);
            Assert(note.Markdown == "- [x] 第二\n- [ ] 第一\n- [ ] 第三", "Alt+Up moves a task item up while keeping its state");
            note.Key(Key.Down, ModifierKeys.Alt);
            note.Key(Key.Down, ModifierKeys.Alt);
            Assert(note.Markdown == "- [ ] 第一\n- [ ] 第三\n- [x] 第二", "Alt+Down moves a task item down");
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(note.Markdown == "- [ ] 第一\n- [x] 第二\n- [ ] 第三", "undo reverses Alt+Down item movement");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("第一段\n\n# 折叠节\n\n隐藏内容\n\n结尾");
        try
        {
            var editor = (NoteEditor)note.Editor;
            editor.ToggleHeadingFold(note.Body(1));
            note.End(note.Body(1));
            note.Key(Key.Up, ModifierKeys.Alt);
            Assert(NoteEditor.IsHeadingFolded(note.Body(0)) &&
                   note.Markdown == "# 折叠节\n\n隐藏内容\n\n结尾\n\n第一段",
                $"Alt+Up moves a folded heading together with its folded section (actual={note.Markdown.Replace("\n", "\\n")})");
        }
        finally { note.Window.DisposeWindow(); }

        // Esc finishes editing cleanly.
        note = new EditorSession("内容");
        try
        {
            Assert(!note.Editor.IsReadOnly, "note starts in editing mode");
            note.Key(Key.Escape);
            Assert(note.Editor.IsReadOnly, "Escape exits editing mode");
        }
        finally { note.Window.DisposeWindow(); }

        // Per-note AlwaysOnTop pin toggle and nested folded heading persistence round-trip through NoteStore.
        var store = new NoteStore(Path.Combine(temp, "ux-persist"));
        var persisted = new EditorSession("# 一节\n\n说明\n\n## 子节\n\n- [x] 已完成\n\n# 二节\n\n结尾");
        try
        {
            var editor = (NoteEditor)persisted.Editor;
            persisted.Window.SetAlwaysOnTop(false);
            Assert(!persisted.Window.Topmost && !persisted.Window.Data.AlwaysOnTop,
                "unpinning a note updates Topmost and its saved flag");
            Invoke(persisted.Window, "ToggleFoldAndSave", persisted.Body(2));
            Invoke(persisted.Window, "ToggleFoldAndSave", persisted.Body(0));
            Assert(persisted.Window.Data.FoldedHeadings is [0, 1],
                $"nested folds record both heading indices (actual={string.Join(",", persisted.Window.Data.FoldedHeadings ?? [])})");
            store.Save([persisted.Window.Data]);
        }
        finally { persisted.Window.DisposeWindow(); }

        var loadedData = store.Load().Single();
        var reopenedNote = new Window2(loadedData);
        try
        {
            var reopenedEditor = Find<NoteEditor>((DependencyObject)reopenedNote.Content);
            Assert(!reopenedNote.Topmost && !reopenedNote.Data.AlwaysOnTop &&
                   NoteEditor.IsHeadingFolded((Paragraph)reopenedEditor.Document.Blocks.FirstBlock) &&
                   !reopenedEditor.CanUndo,
                "reopening restores the unpinned flag and nested fold state without polluting undo history");
            reopenedEditor.ToggleHeadingFold((Paragraph)reopenedEditor.Document.Blocks.FirstBlock);
            var subheading = reopenedEditor.Document.Blocks.OfType<Paragraph>().ElementAt(2);
            Assert(NoteEditor.IsHeadingFolded(subheading), "expanding the restored outer fold preserves the restored inner fold");
        }
        finally { reopenedNote.DisposeWindow(); }
    }

    private static void TestPreserveFormatWhenEmptyingLine()
    {
        var note = new EditorSession("## **标粗**");
        try
        {
            var bar = FormattingBar(note.Window);
            var heading = FindFormatButton(bar, "标题");
            var bold = FindFormatButton(bar, "粗体");
            note.End(note.Body());
            note.Key(Key.Back);
            note.Key(Key.Back);
            DrainFormatting();
            Assert(heading.IsChecked == true && bold.IsChecked == true && note.Markdown == "## ",
                "deleting all text in a bold heading preserves both heading and inline bold");
            note.Type("新");
            Assert(note.Markdown == "## <strong>新</strong>", "typing in a cleared bold heading keeps both formats");
            note.Key(Key.Back);
            note.ToggleFormat("标题");
            note.Type("正文粗");
            Assert(note.Markdown == "<strong>正文粗</strong>" && note.Body().Inlines.FirstInline.FontSize == 14,
                "toggling heading off on a cleared bold heading keeps bold at body size");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("# 一节\n\n隐藏内容\n\n# 二节");
        try
        {
            var editor = (NoteEditor)note.Editor;
            var first = note.Body();
            editor.ToggleHeadingFold(first);
            note.End(first);
            note.Key(Key.Back);
            note.Key(Key.Back);
            Assert(NoteEditor.IsHeadingFolded(first) && MarkdownView.HeadingLevel(first) == 1,
                "deleting all text of a folded heading keeps the heading and its fold intact");
            note.Type("新节");
            Assert(NoteEditor.IsHeadingFolded(first) && note.Markdown == "# 新节\n\n隐藏内容\n\n# 二节",
                "retyping a cleared folded heading preserves the folded section");
            note.Key(Key.Back);
            note.Key(Key.Back);
            note.Key(Key.Back);
            Assert(!NoteEditor.IsHeadingFolded(first) && MarkdownView.HeadingLevel(first) == 0 &&
                   note.Markdown == "<br>\n\n隐藏内容\n\n# 二节",
                "a subsequent Backspace on an empty folded heading resets it and unfolds its section");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("上段\n\n---\n\n## 字");
        try
        {
            note.End(note.Body(2));
            note.Key(Key.Back);
            Assert(note.Markdown == "上段\n\n---\n\n## ", "deleting heading text after a divider keeps the heading");
            note.Key(Key.Back);
            Assert(note.Markdown == "上段\n\n---\n\n<br>", "a second Backspace on a heading after a divider drops the heading");
            note.Key(Key.Back);
            Assert(note.Markdown == "上段\n\n---", "a third Backspace removes the empty paragraph while preserving the divider");
        }
        finally { note.Window.DisposeWindow(); }

        foreach (var (markdown, expected) in new[]
        {
            ("## Title", "## 新"),
            ("**bold**", "<strong>新</strong>"),
            ("*italic*", "<em>新</em>"),
            ("<u>under</u>", "<u>新</u>"),
            ("~~strike~~", "<s>新</s>"),
            ("`code`", "`新`"),
            ("- item", "- 新"),
            ("1. item", "1. 新"),
            ("- [ ] task", "- [ ] 新"),
            ("- [x] done", "- [x] 新"),
            ("> quote", "> 新"),
            ("```cs\ncode\n```", "```cs\n新\n```")
        })
        {
            note = new EditorSession(markdown);
            try
            {
                var line = note.Editor.Document.Blocks.FirstBlock switch
                {
                    Paragraph p => p,
                    List list => (Paragraph)list.ListItems.FirstListItem.Blocks.FirstBlock,
                    Section section => (Paragraph)section.Blocks.FirstBlock,
                    _ => throw new InvalidOperationException()
                };
                note.Start(line);
                note.Key(Key.End, ModifierKeys.Shift);
                note.Key(Key.Back);
                note.Type("新");
                Assert(note.Markdown == expected,
                    $"Home+Shift+End+Backspace keeps line formatting for {markdown.Replace("\n", "\\n")} (actual={note.Markdown.Replace("\n", "\\n")})");
            }
            finally { note.Window.DisposeWindow(); }
        }

        note = new EditorSession("上文\n\n**粗体**\n\n下文");
        try
        {
            note.Start(note.Body(1));
            note.Key(Key.End, ModifierKeys.Shift);
            note.Key(Key.Delete);
            note.Type("替换");
            Assert(note.Markdown == "上文\n\n<strong>替换</strong>\n\n下文",
                "Home+Shift+End+Delete clears only the current line without merging the next paragraph or losing bold");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("这是一段足够长的文字，用来确认换行段落里在第一行按 Shift+End 只会选中第一行而不会选到第二行。");
        try
        {
            var paragraph = note.Body();
            note.Start(paragraph);
            note.Key(Key.End, ModifierKeys.Shift);
            Assert(note.Editor.Selection.Text.Length > 0 &&
                   note.Editor.Selection.End.CompareTo(paragraph.ContentEnd.GetInsertionPosition(LogicalDirection.Backward)) < 0,
                "Shift+End on the first visual line of a wrapped paragraph stops at that visual line");
        }
        finally { note.Window.DisposeWindow(); }

        foreach (var (markdown, expected, expectStrikeButton) in new[]
        {
            ("- [ ] **待粗**", "- [ ] <strong>新</strong>", false),
            ("- [x] **完粗**", "- [x] <strong>新</strong>", false),
            ("- [x] 完成", "- [x] 新", false),
            ("- [x] <s>手删</s>", "- [x] <s>新</s>", true)
        })
        {
            foreach (var action in new[] { "back", "del", "seldel", "cut" })
            {
                note = new EditorSession(markdown);
                try
                {
                    var row = note.Row(0);
                    var strike = FindFormatButton(FormattingBar(note.Window), "删除线");
                    if (action == "back")
                    {
                        note.End(row);
                        note.Key(Key.Back);
                        note.Key(Key.Back);
                    }
                    else if (action == "del")
                    {
                        note.Start(row);
                        note.Key(Key.Delete);
                        note.Key(Key.Delete);
                    }
                    else
                    {
                        note.Select(row, row);
                        if (action == "seldel") note.Key(Key.Delete);
                        else note.Key(Key.X, ModifierKeys.Control);
                    }
                    DrainFormatting();
                    Assert(strike.IsChecked == expectStrikeButton,
                        $"clearing a task via {action} reports accurate strikethrough state for {markdown} (actual={strike.IsChecked})");
                    note.Type("新");
                    Assert(note.Markdown == expected,
                        $"clearing a task via {action} preserves inline marks for {markdown} (actual={note.Markdown})");
                }
                finally { note.Window.DisposeWindow(); }
            }
        }
    }

    private static void TestHeadingPrefixOnExistingText()
    {
        var note = new EditorSession("已有文字");
        try
        {
            note.Start(note.Body());
            note.Type("## 新前缀 ");
            Assert(note.Markdown == "## 新前缀 已有文字" && note.Editor.Document.Blocks.Count == 1 &&
                   NoteLists.InlineText(NoteLists.TextStart(note.Body()), note.Editor.CaretPosition) == "新前缀 ",
                "a composed Markdown prefix formats existing text and keeps the caret beside the inserted words");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession("已有文字");
        try
        {
            note.Start(note.Body());
            var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, "## "), false, DataFormats.UnicodeText);
            note.Editor.RaiseEvent(paste);
            Assert(paste.CommandCancelled && note.Markdown == "## 已有文字" && note.Editor.Document.Blocks.Count == 1,
                "pasting a heading marker at the start formats the existing line");
        }
        finally { note.Window.DisposeWindow(); }

        note = new EditorSession(@"\#\# 已有文字");
        try
        {
            note.End(note.Body());
            note.Key(Key.Enter);
            Assert(note.Markdown == "## 已有文字\n\n<br>" && MarkdownView.HeadingLevel(note.Body(1)) == 0,
                "Enter commits a completed heading and moves to body text");
        }
        finally { note.Window.DisposeWindow(); }
    }

    private static void TestHeadingFolding()
    {
        var note = new EditorSession("# 一节\n\n说明\n\n## 子节\n\n- [x] 已完成\n\n### 深层\n\n内容\n\n# 二节\n\n结尾");
        try
        {
            var editor = (NoteEditor)note.Editor;
            var markdown = editor.Markdown;
            editor.ToggleHeadingFold(note.Body(2));
            Assert(NoteEditor.IsHeadingFolded(note.Body(2)) && note.Body(4).Inlines.FirstInline is Run { Text: "二节" } &&
                   editor.Markdown == markdown && note.Window.PlainText.Contains("已完成", StringComparison.Ordinal),
                "folding a subheading hides its descendants through the next higher heading and retains saved and searchable content");

            editor.ToggleHeadingFold(note.Body());
            Assert(NoteEditor.IsHeadingFolded(note.Body()) && editor.Document.Blocks.Count == 4 && editor.Markdown == markdown,
                "folding the parent leaves the sibling chapter visible and preserves the document");
            Assert(MarkdownWriter.WriteSelection(editor.Document, new TextRange(editor.Document.ContentStart, editor.Document.ContentEnd)) == markdown,
                "copying the whole folded note keeps the hidden chapters in its Markdown");
            Invoke(note.Window, "FinishEditing");
            editor.ToggleHeadingFold(note.Body());
            Assert(editor.IsReadOnly && NoteEditor.IsHeadingFolded(note.Body(2)) && editor.Markdown == markdown,
                "expanding in reading mode restores the previously folded child state");

            Invoke(note.Window, "BeginEditing");
            note.Start(note.Body(4));
            note.Key(Key.Back);
            Assert(!NoteEditor.IsHeadingFolded(note.Body(2)) && editor.Markdown == markdown &&
                   note.Row(3).Inlines.FirstInline is InlineUIContainer { Child: CheckBox { IsChecked: true } },
                "Backspace beside folded content expands it and preserves the checked task");
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(NoteEditor.IsHeadingFolded(note.Body(2)) && editor.Markdown == markdown,
                "undo of a fold transition retains full note contents");
            note.Start(note.Body(2));
            note.ToggleFormat("标题");
            Assert(editor.Markdown == markdown.Replace("## 子节", "子节", StringComparison.Ordinal),
                "clearing a folded heading restores its body in the same edit");
        }
        finally { note.Window.DisposeWindow(); }

        const string original = "正文\n\n# 第一节\n\n隐藏内容\n\n# 第二节\n\n结尾";
        note = new EditorSession(original);
        try
        {
            var editor = (NoteEditor)note.Editor;
            editor.ToggleHeadingFold(note.Body(1));
            note.Select(note.Body(), note.Body(1));
            note.Type("替换");
            Assert(note.Markdown == "替换\n\n隐藏内容\n\n# 第二节\n\n结尾" && editor.Document.Blocks.All(block => block is Paragraph),
                "replacing a folded title with body text shows its content and keeps the sibling chapter");
            note.Key(Key.Z, ModifierKeys.Control);
            Assert(note.Markdown == original && NoteEditor.IsHeadingFolded(note.Body(1)),
                "one undo restores the title and its original fold");
        }
        finally { note.Window.DisposeWindow(); }
    }

    private static void TestDividerTyping()
    {
        var note = new EditorSession("上段");
        note.End(note.Body());
        note.Key(Key.Enter);
        note.Type("---", drain: false);
        note.Key(Key.Enter);
        Assert(note.Markdown == "上段\n\n---" && MarkdownView.IsDivider(note.Editor.Document.Blocks.LastBlock),
            "Enter after three dashes inserts a divider without saving an empty paragraph");
        note.Key(Key.Back);
        Assert(note.Markdown == "上段\n\n---", "Backspace at the divider's continuation position keeps the divider");
        note.Key(Key.Z, ModifierKeys.Control);
        Assert(note.Body(1).Inlines.OfType<Run>().Any(run => run.Text == "---") && MarkdownView.FormatOf(note.Body(1)) == null,
            "undo restores the three literal dashes");
        note.Key(Key.Y, ModifierKeys.Control);
        note.Type("下段");
        Assert(note.Markdown == "上段\n\n---\n\n下段", "redo keeps subsequent typing below the divider");
        CheckDividerSpacing(note);
        var reopened = new EditorSession(note.Markdown);
        var divider = (BlockUIContainer)reopened.Editor.Document.Blocks.ElementAt(1);
        Assert(MarkdownView.IsDivider(divider) && divider.Child is Border { ActualHeight: 1, ActualWidth: > 240 },
            "the typed divider reopens with the Markdown divider formatting");
        CheckDividerSpacing(reopened);
        reopened.Window.DisposeWindow();
        note.Window.DisposeWindow();

        note = new EditorSession("上段\n\n---\n\n<br>\n\n下段");
        note.Start(note.Body(2));
        note.Key(Key.Back);
        Assert(note.Markdown == "上段\n\n---\n\n下段" && note.Editor.CaretPosition.Paragraph == note.Body(2),
            "deleting an existing blank below a divider removes just that blank");
        note.Key(Key.Back);
        Assert(note.Markdown == "上段\n\n---\n\n下段", "holding Backspace at the next paragraph keeps the divider");
        note.Window.DisposeWindow();

        note = new EditorSession("上段\n\n---\n\n<br>");
        Assert(MarkdownView.IsDivider(note.Editor.Document.Blocks.LastBlock),
            "opening an older note drops the trailing paragraph saved by the divider shortcut");
        note.Editor.CaretPosition = note.Editor.Document.ContentEnd;
        note.Type("下段");
        Assert(note.Markdown == "上段\n\n---\n\n下段", "typing after a reopened terminal divider starts directly below it");
        note.Window.DisposeWindow();

        note = new EditorSession("");
        note.Type("---", drain: false);
        note.Key(Key.Space, drain: false);
        note.Type("续写", drain: false);
        note.Key(Key.Enter);
        Assert(note.Markdown == "---\n\n续写\n\n<br>", "Space transforms three dashes without losing fast subsequent typing");
        note.Window.DisposeWindow();

        note = new EditorSession("上段");
        note.End(note.Body());
        var content = new DataObject(DataFormats.UnicodeText, "---");
        var paste = new DataObjectPastingEventArgs(content, false, DataFormats.UnicodeText);
        note.Editor.RaiseEvent(paste);
        note.Type("下段");
        Assert(paste.CommandCancelled && note.Markdown == "上段\n\n---\n\n下段" &&
               note.Editor.CaretPosition.Paragraph == note.Body(2),
            "pasting a divider leaves a writable paragraph below it");
        note.Window.DisposeWindow();

        var code = new EditorSession("~~~txt\n~~~");
        code.End(code.Body());
        code.Type("---", drain: false);
        code.Key(Key.Enter);
        Assert(MarkdownView.FormatOf(code.Body()) is MarkdownView.CodeBlockInfo && code.Markdown.Contains("\n---\n", StringComparison.Ordinal),
            "three dashes inside a fenced code block remain code");
        code.Window.DisposeWindow();
    }

    private static void CheckDividerSpacing(EditorSession note)
    {
        static double Spacing(FlowDocument document)
        {
            double Top(Paragraph paragraph) => NoteLists.TextStart(paragraph).GetCharacterRect(LogicalDirection.Forward).Top;
            return Top((Paragraph)document.Blocks.LastBlock) - Top((Paragraph)document.Blocks.FirstBlock);
        }

        static double PreviewSpacing(Window2 window)
        {
            var viewer = new FlowDocumentScrollViewer { Document = window.CreatePreview(), IsToolBarVisible = false };
            viewer.Measure(new Size(320, 120));
            viewer.Arrange(new Rect(0, 0, 320, 120));
            viewer.UpdateLayout();
            return Spacing(viewer.Document);
        }

        var plain = new EditorSession("上段\n\n下段");
        try
        {
            var editorExtra = Spacing(note.Editor.Document) - Spacing(plain.Editor.Document);
            var previewExtra = PreviewSpacing(note.Window) - PreviewSpacing(plain.Window);
            Assert(editorExtra is > 0 and < 8 && previewExtra is > 0 and < 10,
                $"the divider adds the rule and spacing without a body line (editor={editorExtra:F2}, preview={previewExtra:F2})");
        }
        finally { plain.Window.DisposeWindow(); }
    }

    private sealed class EditorSession
    {
        private readonly OfflineKeyboard keyboard = offlineKeyboard;
        private readonly OfflineInputSource input;
        internal Window2 Window { get; }
        internal RichTextBox Editor { get; }
        internal string Markdown => Window.Data.Markdown;

        internal EditorSession(string markdown)
        {
            Window = new Window2(new NoteData { Markdown = markdown });
            Editor = (RichTextBox)typeof(Window2).GetField("editor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Window);
            var surface = (FrameworkElement)Window.Content;
            surface.Measure(new Size(320, 320));
            surface.Arrange(new Rect(0, 0, 320, 320));
            surface.UpdateLayout();
            input = new OfflineInputSource { RootVisual = Editor };
            Invoke(Window, "BeginEditing");
        }

        internal Paragraph Body(int index = 0) => (Paragraph)Editor.Document.Blocks.ElementAt(index);
        internal List List(int index) => (List)Editor.Document.Blocks.ElementAt(index);
        internal Paragraph Row(int listIndex, int rowIndex = 0)
            => (Paragraph)List(listIndex).ListItems.ElementAt(rowIndex).Blocks.FirstBlock;

        private static TextPointer TextStart(Paragraph paragraph) =>
            (paragraph.Inlines.FirstInline is InlineUIContainer marker ? marker.ElementEnd : paragraph.ContentStart)
            .GetInsertionPosition(LogicalDirection.Forward);

        internal void Start(Paragraph paragraph) => Editor.CaretPosition = TextStart(paragraph);
        internal void End(Paragraph paragraph) => Editor.CaretPosition = paragraph.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        internal void Select(Paragraph first, Paragraph last, bool excludeEnd = false)
            => Editor.Selection.Select(TextStart(first), excludeEnd ? TextStart(last) : last.ContentEnd);

        internal void ToggleFormat(string name)
        {
            FormatToggle(FindFormatButton(FormattingBar(Window), name)).Toggle();
            Drain();
        }

        internal void Key(Key key, ModifierKeys modifiers = ModifierKeys.None, bool drain = true)
        {
            keyboard.ActiveModifiers = modifiers;
            var args = new KeyEventArgs(keyboard, input, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Editor.RaiseEvent(args);
            if (!args.Handled)
            {
                args.RoutedEvent = Keyboard.KeyDownEvent;
                Editor.RaiseEvent(args);
            }
            keyboard.ActiveModifiers = ModifierKeys.None;
            if (drain) Drain();
        }

        internal void Type(string text, bool drain = true)
        {
            var composition = new TextComposition(InputManager.Current, Editor, text);
            Editor.RaiseEvent(new TextCompositionEventArgs(keyboard, composition) { RoutedEvent = TextCompositionManager.TextInputEvent });
            if (drain) Drain();
        }

        private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }
}
