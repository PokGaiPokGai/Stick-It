using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace StickyNotesDemo;

public partial class MainWindow : Window
{
    private const string StartupRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "Stick It";
    internal static Func<bool> ReadStartupEnabled = ReadRegistryStartup;
    internal static Action<bool> WriteStartupEnabled = WriteRegistryStartup;

    private readonly NoteStore store;
    private NoteSettings settings;
    private readonly List<Window2> notes=new();
    private readonly HashSet<IntPtr> visibleNotes = new();
    private readonly DispatcherTimer noteOrderTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer saveTimer;
    private readonly DispatcherTimer fontPreviewTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(75) };
    private readonly DispatcherTimer undoDeleteTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private NoteData lastDeletedNote;
    private bool allNotesHidden;
    private bool draggingFontSize;
    private bool draggingHeightLimit;
    private readonly GameMouseMonitor gameMouse;
    private System.Windows.Forms.NotifyIcon tray;
    private System.Windows.Forms.ContextMenuStrip trayMenu;
    private System.Windows.Forms.ToolStripMenuItem trayMouseMode;
    private System.Windows.Forms.ToolStripMenuItem trayToggleNotes;
    private System.Drawing.Icon trayArtwork;
    private HwndSource source;
    private bool hotkeyRegistered;
    private bool exiting;

    public MainWindow(NoteStore store) : this(store, store.LoadSettings()) { }

    private MainWindow(NoteStore store, NoteSettings settings)
    {
        this.store=store;
        this.settings = settings;
        saveTimer=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(600) };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); Save(); };
        undoDeleteTimer.Tick += (_, _) => DismissUndoDelete();
        noteOrderTimer.Tick += (_, _) => DesktopIntegration.RestoreNoteOrder(visibleNotes);
        gameMouse = new GameMouseMonitor(SetNotesMousePassthrough, MouseModeFailed);
        InitializeComponent();
        RandomNoteColor.IsChecked = settings.RandomNewNoteColor;
        AutoMouseMode.IsChecked = settings.AutoGameMousePassthrough;
        StartWithWindows.IsChecked = ReadStartupEnabled();
        FontSizeSlider.Minimum = NoteSettings.MinFontSizePercent;
        FontSizeSlider.Maximum = NoteSettings.MaxFontSizePercent;
        FontSizeSlider.TickFrequency = FontSizeSlider.SmallChange = NoteSettings.FontSizeStep;
        FontSizeSlider.Value = settings.FontSizePercent;
        FontSizeSlider.ValueChanged += FontSizeChanged;
        HeightLimitSlider.Minimum = NoteSettings.MinNoteHeightPercent;
        HeightLimitSlider.Maximum = NoteSettings.MaxNoteHeightPercent;
        HeightLimitSlider.TickFrequency = HeightLimitSlider.SmallChange = NoteSettings.NoteHeightStep;
        HeightLimitSlider.Value = settings.NoteHeightLimitPercent;
        HeightLimitSlider.ValueChanged += HeightLimitChanged;
        fontPreviewTimer.Tick += (_, _) =>
        {
            fontPreviewTimer.Stop();
            PreviewTextScale(FontSizeSlider.Value / 100);
        };
        ApplyFontSize();
    }
    public void Start(bool atSignIn = false)
    {
        var openNotes = LoadNotesToRestore();
        trayArtwork = LoadTrayArtwork();
        trayMenu=new System.Windows.Forms.ContextMenuStrip();
        trayMenu.Items.Add("打开便签列表",null,(_,_)=>ShowLibrary());
        trayMenu.Items.Add("新建便签    Shift + Alt + W",null,(_,_)=>CreateNote());
        trayToggleNotes = new System.Windows.Forms.ToolStripMenuItem("隐藏所有桌面便签", null, (_, _) => ToggleAllDesktopNotes());
        trayMenu.Items.Add(trayToggleNotes);
        trayMouseMode = new System.Windows.Forms.ToolStripMenuItem("游戏鼠标自动穿透") { CheckOnClick = true, Checked = settings.AutoGameMousePassthrough };
        trayMouseMode.Click += (_, _) => SetMouseMode(trayMouseMode.Checked);
        trayMenu.Items.Add(trayMouseMode);
        trayMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        trayMenu.Items.Add("保存并退出",null,(_,_)=>ExitApp());
        tray=new System.Windows.Forms.NotifyIcon { Text="Stick It", Icon=trayArtwork, ContextMenuStrip=trayMenu, Visible=true };
        tray.MouseClick += (_,e)=> { if(e.Button==System.Windows.Forms.MouseButtons.Left) ShowLibrary(); };
        if (atSignIn)
        {
            ShowInTaskbar = false;
            new WindowInteropHelper(this).EnsureHandle();
        }
        else ShowLibrary();
        if (settings.AutoGameMousePassthrough) gameMouse.Start();
        foreach (var note in openNotes) note.Open(activate: !atSignIn);
    }

    private static bool ReadRegistryStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKey, writable: false);
            return key?.GetValue(StartupValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static void WriteRegistryStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupRunKey)
            ?? throw new IOException("无法打开开机启动注册表项。");
        if (enabled)
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) throw new IOException("无法获取程序路径。");
            key.SetValue(StartupValueName, $"\"{path}\" --startup");
        }
        else
        {
            key.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }

    private Window2[] LoadNotesToRestore()
    {
        var saved = store.Load();
        var retained = saved.FindAll(note => !MarkdownView.IsBlankNote(note.Markdown));
        if (retained.Count != saved.Count && SaveNotes(retained)) saved = retained;
        return saved.Select(AddNote).Where(note => note.Data.IsOpen).ToArray();
    }

    private static System.Drawing.Icon LoadTrayArtwork()
    {
        using var stream = Application.GetResourceStream(
            new Uri("pack://application:,,,/Stick It;component/Assets/StickIt.ico")).Stream;
        // NotifyIcon submits this handle directly to Windows, so select the small frame here.
        return new System.Drawing.Icon(stream, DesktopIntegration.TrayIconSize());
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        source=HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source.AddHook(WindowMessage);
        hotkeyRegistered=DesktopIntegration.RegisterHotKey(source.Handle,DesktopIntegration.HotkeyId,DesktopIntegration.HotkeyModifiers,DesktopIntegration.HotkeyKey);
        if(!hotkeyRegistered) Report("Shift + Alt + W 注册失败，可能已被其他程序占用。仍可用 + 或托盘新建便签。");
    }
    private IntPtr WindowMessage(IntPtr hwnd,int message,IntPtr wParam,IntPtr lParam,ref bool handled)
    {
        if(message==0x0312 && wParam.ToInt32()==DesktopIntegration.HotkeyId) { CreateNote(); handled=true; }
        return IntPtr.Zero;
    }
    private Window2 AddNote(NoteData data)
    {
        var note=new Window2(data); notes.Add(note);
        IntPtr visibleHandle = IntPtr.Zero;
        void SyncPinnedOrder()
        {
            if (note.IsVisible && note.Data.AlwaysOnTop)
            {
                visibleHandle = new WindowInteropHelper(note).Handle;
                visibleNotes.Add(visibleHandle);
                noteOrderTimer.Start();
            }
            else
            {
                visibleNotes.Remove(visibleHandle);
                if (visibleNotes.Count == 0) noteOrderTimer.Stop();
            }
        }
        note.IsVisibleChanged += (_, _) => SyncPinnedOrder();
        note.AlwaysOnTopChanged += SyncPinnedOrder;
        note.SetTextScale((ScaleTransform)Resources["DocumentTextScale"]);
        note.SetHeightLimit(settings.NoteHeightLimitPercent);
        note.Changed+=QueueSave;
        note.CardChanged+=RefreshVisibleList;
        note.DeleteRequested+=()=>DeleteNote(note);
        note.NewNoteRequested+=CreateNote;
        note.FontZoomRequested+=AdjustFontSize;
        note.SetMousePassthrough(gameMouse.Passthrough);
        return note;
    }

    private void AdjustFontSize(int stepDelta)
    {
        var next = Math.Clamp(settings.FontSizePercent + stepDelta * NoteSettings.FontSizeStep,
            NoteSettings.MinFontSizePercent, NoteSettings.MaxFontSizePercent);
        if (next != settings.FontSizePercent) FontSizeSlider.Value = next;
    }

    private void ToggleAllDesktopNotes()
    {
        allNotesHidden = !allNotesHidden;
        if (allNotesHidden)
            foreach (var note in notes) { if (note.IsVisible) note.HideTemporarily(); }
        else
            foreach (var note in notes) note.RestoreTemporarily();
        UpdateTrayNotesToggle();
    }

    private void UpdateTrayNotesToggle()
    {
        if (trayToggleNotes != null)
            trayToggleNotes.Text = allNotesHidden ? "显示所有桌面便签" : "隐藏所有桌面便签";
    }

    private void SetNotesMousePassthrough(bool enabled)
    {
        foreach (var note in notes) note.SetMousePassthrough(enabled);
    }
    private void SetMouseMode(bool enabled)
    {
        if (enabled != settings.AutoGameMousePassthrough &&
            !TrySaveSettings(settings with { AutoGameMousePassthrough = enabled }))
        {
            AutoMouseMode.IsChecked = settings.AutoGameMousePassthrough;
            if (trayMouseMode != null) trayMouseMode.Checked = settings.AutoGameMousePassthrough;
            return;
        }
        AutoMouseMode.IsChecked = enabled;
        if (trayMouseMode != null) trayMouseMode.Checked = enabled;
        if (enabled) gameMouse.Start();
        else gameMouse.Stop();
    }
    private void MouseModeFailed(Win32Exception error)
    {
        AutoMouseMode.IsChecked = false;
        if (trayMouseMode != null) trayMouseMode.Checked = false;
        Report("游戏鼠标自动穿透已停用：" + error.Message);
    }
    private void MouseModeClick(object sender, RoutedEventArgs e) => SetMouseMode(AutoMouseMode.IsChecked == true);
    private void StartWithWindowsClick(object sender, RoutedEventArgs e)
    {
        var enabled = StartWithWindows.IsChecked == true;
        try { WriteStartupEnabled(enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            StartWithWindows.IsChecked = !enabled;
            Report("开机自动启动未能设置：" + error.Message);
        }
    }
    private void RandomNoteColorClick(object sender, RoutedEventArgs e)
    {
        if (!TrySaveSettings(settings with { RandomNewNoteColor = RandomNoteColor.IsChecked == true }))
            RandomNoteColor.IsChecked = settings.RandomNewNoteColor;
    }

    private void FontSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Range automation can set values between the slider's pointer and keyboard ticks.
        var percent = NoteSettings.FontSizeStep * Math.Round(e.NewValue / NoteSettings.FontSizeStep, MidpointRounding.AwayFromZero);
        if (percent != e.NewValue) { FontSizeSlider.Value = percent; return; }
        if (draggingFontSize) fontPreviewTimer.Start();
        else if (percent != settings.FontSizePercent) SaveFontSize();
    }

    private void FontSizeDragStarted(object sender, DragStartedEventArgs e) => draggingFontSize = true;

    private void FontSizeDragCompleted(object sender, DragCompletedEventArgs e)
    {
        draggingFontSize = false;
        fontPreviewTimer.Stop();
        if (e.Canceled) FontSizeSlider.Value = settings.FontSizePercent;
        SaveFontSize();
    }

    private void SaveFontSize()
    {
        var percent = (int)FontSizeSlider.Value;
        if (percent != settings.FontSizePercent && !TrySaveSettings(settings with { FontSizePercent = percent }))
            FontSizeSlider.Value = settings.FontSizePercent;
        ApplyFontSize();
    }

    private void ApplyFontSize()
    {
        var scale = settings.FontSizePercent / 100.0;
        PreviewTextScale(scale);
        // Keep the settings layout steady under the pointer until the drag ends.
        FontSize = SystemFonts.MessageFontSize * scale;
        foreach (var size in new[] { 9, 12, 13, 14, 17, 22 })
            Resources["FontSize" + size] = size * scale;
    }

    private void PreviewTextScale(double scale)
    {
        if (Resources["DocumentTextScale"] is ScaleTransform previous && previous.ScaleX == scale) return;
        var transform = new ScaleTransform(scale, scale);
        transform.Freeze();
        Resources["DocumentTextScale"] = transform;
        foreach (var note in notes) note.SetTextScale(transform);
    }

    private void HeightLimitChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var percent = NoteSettings.NoteHeightStep * Math.Round(e.NewValue / NoteSettings.NoteHeightStep, MidpointRounding.AwayFromZero);
        if (percent != e.NewValue) { HeightLimitSlider.Value = percent; return; }
        if (!draggingHeightLimit) SaveHeightLimit();
    }

    private void HeightLimitDragStarted(object sender, DragStartedEventArgs e) => draggingHeightLimit = true;

    private void HeightLimitDragCompleted(object sender, DragCompletedEventArgs e)
    {
        draggingHeightLimit = false;
        if (e.Canceled) HeightLimitSlider.Value = settings.NoteHeightLimitPercent;
        else SaveHeightLimit();
    }

    private void SaveHeightLimit()
    {
        var percent = (int)HeightLimitSlider.Value;
        if (percent == settings.NoteHeightLimitPercent) return;
        if (!TrySaveSettings(settings with { NoteHeightLimitPercent = percent }))
        {
            HeightLimitSlider.Value = settings.NoteHeightLimitPercent;
            return;
        }
        foreach (var note in notes) note.SetHeightLimit(percent);
    }

    private bool TrySaveSettings(NoteSettings updated)
    {
        try
        {
            store.SaveSettings(updated);
            settings = updated;
            return true;
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            Report("设置未能保存：" + error.Message);
            return false;
        }
    }
    private void CreateNote()
    {
        if (allNotesHidden) { allNotesHidden = false; UpdateTrayNotesToggle(); }
        var note=AddNote(settings.CreateNote(Random.Shared));
        note.Open(edit:true, atCursor:true);
        OnNotesChanged();
    }
    private void OnNotesChanged()
    {
        QueueSave();
        RefreshVisibleList();
    }
    private void QueueSave()
    {
        if(exiting) return;
        saveTimer.Stop(); saveTimer.Start();
    }
    private void RefreshVisibleList()
    {
        if(!exiting && IsVisible) RefreshList();
    }
    public void ShowLibrary() { ShowSettings(false); ShowInTaskbar=true; Show(); WindowState=WindowState.Normal; Activate(); RefreshList(); }
    private void ShowSettings(bool showSettings)
    {
        NotesPage.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = SettingsPage.Visibility;
        NewNoteButton.Visibility = SettingsButton.Visibility = NotesPage.Visibility;
        PageTitle.Text = showSettings ? "设置" : "便笺";
        if (IsActive) (showSettings ? BackButton : SettingsButton).Focus();
    }
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.F && e.KeyboardDevice.Modifiers == ModifierKeys.Control)
        {
            if (SettingsPage.Visibility == Visibility.Visible) ShowSettings(false);
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (SettingsPage.Visibility == Visibility.Visible)
            {
                ShowSettings(false);
                e.Handled = true;
            }
            else if (SearchBox.Text.Length > 0)
            {
                SearchBox.Clear();
                e.Handled = true;
            }
        }
    }
    private void RefreshList()
    {
        if(NoteList==null) return;
        var hasText = SearchBox.Text.Length > 0;
        var query=SearchBox.Text.Trim();
        var matches = query.Length == 0 ? notes : notes.Where(note => note.PlainText.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        var rows=matches
            .OrderByDescending(n=>n.Data.Modified).Select(n=>new NoteCard(n)).ToArray();
        NoteList.ItemsSource=rows;
        SearchHint.Visibility=hasText ? Visibility.Collapsed : Visibility.Visible;
        SearchIcon.Visibility=hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearSearchButton.Visibility=hasText ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility=rows.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text=query.Length==0 ? "还没有便签" : "没有找到匹配的便签";
    }
    private bool Save() => SaveNotes(notes.Select(note => note.Data).ToList());

    private bool SaveNotes(List<NoteData> records)
    {
        try { store.Save(records); return true; }
        catch(Exception error) when(error is IOException || error is UnauthorizedAccessException)
        { Report("便签未能保存："+error.Message); return false; }
    }
    private void Report(string message) { StatusText.Text=message; StatusText.Visibility=Visibility.Visible; }
    private void DeleteNote(Window2 note, bool confirm = true)
    {
        if(confirm && MessageBox.Show("删除这张便签？", "Stick It", MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        lastDeletedNote = note.Data;
        notes.Remove(note);
        note.DisposeWindow();
        ShowUndoDelete();
        OnNotesChanged();
    }

    private void ShowUndoDelete()
    {
        UndoDeleteBar.Visibility = Visibility.Visible;
        undoDeleteTimer.Stop();
        undoDeleteTimer.Start();
    }

    private void DismissUndoDelete()
    {
        undoDeleteTimer.Stop();
        lastDeletedNote = null;
        UndoDeleteBar.Visibility = Visibility.Collapsed;
    }

    private void UndoDelete()
    {
        if (lastDeletedNote == null) return;
        var restored = AddNote(lastDeletedNote);
        DismissUndoDelete();
        if (restored.Data.IsOpen && IsVisible) restored.Open(activate: false);
        OnNotesChanged();
    }

    private void ExitApp()
    {
        saveTimer.Stop();
        if(!Save()) { ShowLibrary(); return; }
        PrepareForShutdown();
        Application.Current.Shutdown();
    }
    internal bool EndSession()
    {
        if (!Save()) return false;
        PrepareForShutdown();
        return true;
    }
    internal void PrepareForShutdown()
    {
        exiting = true;
        saveTimer.Stop();
        fontPreviewTimer.Stop();
        undoDeleteTimer.Stop();
        noteOrderTimer.Stop();
        gameMouse.Dispose();
        foreach (var note in notes) note.PrepareForShutdown();
        if (hotkeyRegistered) DesktopIntegration.UnregisterHotKey(source.Handle, DesktopIntegration.HotkeyId);
        source?.RemoveHook(WindowMessage);
        tray?.Dispose();
        trayMenu?.Dispose();
        trayArtwork?.Dispose();
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        if(!exiting) { e.Cancel=true; if(Save()) { Hide(); ShowInTaskbar=false; } }
        base.OnClosing(e);
    }
    private void DragTitle(object sender,MouseButtonEventArgs e) { if(e.ButtonState==MouseButtonState.Pressed) DragMove(); }
    private void NewNoteClick(object sender,RoutedEventArgs e)=>CreateNote();
    private void CloseClick(object sender,RoutedEventArgs e)=>Close();
    private void SettingsClick(object sender,RoutedEventArgs e)=>ShowSettings(true);
    private void BackClick(object sender,RoutedEventArgs e)=>ShowSettings(false);
    private void SearchChanged(object sender,TextChangedEventArgs e)=>RefreshList();
    private void ClearSearchClick(object sender, RoutedEventArgs e) { SearchBox.Clear(); SearchBox.Focus(); }
    private void UndoDeleteClick(object sender, RoutedEventArgs e) => UndoDelete();
    private void DismissUndoClick(object sender, RoutedEventArgs e) => DismissUndoDelete();
    private void OpenCard(object sender,RoutedEventArgs e)
    {
        if (allNotesHidden) { allNotesHidden = false; UpdateTrayNotesToggle(); }
        ((Window2)((Button)sender).Tag).Open(edit:true);
    }
    private static Window2 CardNoteFromMenuItem(object sender)
        => (Window2)((Button)((ContextMenu)((MenuItem)sender).Parent).PlacementTarget).Tag;
    private void CardContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button { Tag: Window2 note, ContextMenu: { } menu }) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Name == "ToggleOpenCardItem")
                item.Header = note.Data.IsOpen ? "从桌面收起" : "在桌面显示";
            else if (item.Name == "CardPaletteItem")
            {
                var palette = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4) };
                foreach (var color in NoteData.Colors)
                {
                    var swatch = new Button { Width = 22, Height = 22, Margin = new Thickness(3), Background = (Brush)new BrushConverter().ConvertFromString(color), BorderThickness = new Thickness(0), ToolTip = color };
                    swatch.Click += (_, _) => { note.SetColor(color); menu.IsOpen = false; };
                    palette.Children.Add(swatch);
                }
                item.Header = palette;
            }
        }
    }
    private void ToggleOpenCard(object sender, RoutedEventArgs e)
    {
        var note = CardNoteFromMenuItem(sender);
        if (note.Data.IsOpen) note.Close();
        else
        {
            if (allNotesHidden) { allNotesHidden = false; UpdateTrayNotesToggle(); }
            note.Open(edit: false);
        }
    }
    private void CopyCardPlainText(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(CardNoteFromMenuItem(sender).PlainText); } catch (ExternalException) { }
    }
    private void CopyCardMarkdown(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(CardNoteFromMenuItem(sender).Data.Markdown); } catch (ExternalException) { }
    }
    private void DeleteCard(object sender,RoutedEventArgs e) => DeleteNote(CardNoteFromMenuItem(sender));
    private void SaveClick(object sender,RoutedEventArgs e)=>Save();
    private void ExitClick(object sender,RoutedEventArgs e)=>ExitApp();
}

public sealed class NoteCard
{
    public Window2 Note { get; }
    public Brush Background=>Note.PaperBrush;
    public Visibility OpenIndicatorVisibility => Note.Data.IsOpen ? Visibility.Visible : Visibility.Collapsed;
    public string Time => FormatTime(Note.Data.Modified, DateTime.Today);
    public FlowDocument Preview { get; }
    public NoteCard(Window2 note)
    {
        Note=note;
        Preview = note.CreatePreview();
    }

    internal static string FormatTime(DateTime modified, DateTime today)
    {
        if (modified.Date == today) return modified.ToString("H:mm");
        if (modified.Date == today.AddDays(-1)) return "昨天 " + modified.ToString("H:mm");
        if (modified.Year == today.Year) return modified.ToString("M月d日");
        return modified.ToString("yyyy/M/d");
    }
}
