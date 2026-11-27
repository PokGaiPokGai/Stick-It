using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace StickyNotesDemo;

public partial class MainWindow : Window
{
    private readonly NoteStore store;
    private NoteSettings settings;
    private readonly List<Window2> notes=new();
    private readonly HashSet<IntPtr> visibleNotes = new();
    private readonly DispatcherTimer noteOrderTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer saveTimer;
    private readonly DispatcherTimer fontPreviewTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(75) };
    private bool draggingFontSize;
    private bool draggingHeightLimit;
    private readonly GameMouseMonitor gameMouse;
    private System.Windows.Forms.NotifyIcon tray;
    private System.Windows.Forms.ContextMenuStrip trayMenu;
    private System.Windows.Forms.ToolStripMenuItem trayMouseMode;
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
        noteOrderTimer.Tick += (_, _) => DesktopIntegration.RestoreNoteOrder(visibleNotes);
        gameMouse = new GameMouseMonitor(SetNotesMousePassthrough, MouseModeFailed);
        InitializeComponent();
        RandomNoteColor.IsChecked = settings.RandomNewNoteColor;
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
        trayMouseMode = new System.Windows.Forms.ToolStripMenuItem("游戏鼠标自动穿透") { CheckOnClick = true, Checked = true };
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
        gameMouse.Start();
        foreach (var note in openNotes) note.Open(activate: !atSignIn);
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
        note.IsVisibleChanged += (_, _) =>
        {
            if (note.IsVisible)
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
        };
        note.SetTextScale((ScaleTransform)Resources["DocumentTextScale"]);
        note.SetHeightLimit(settings.NoteHeightLimitPercent);
        note.Changed+=QueueSave;
        note.CardChanged+=RefreshVisibleList;
        note.DeleteRequested+=()=>DeleteNote(note);
        note.SetMousePassthrough(gameMouse.Passthrough);
        return note;
    }
    private void SetNotesMousePassthrough(bool enabled)
    {
        foreach (var note in notes) note.SetMousePassthrough(enabled);
    }
    private void SetMouseMode(bool enabled)
    {
        AutoMouseMode.IsChecked = enabled;
        trayMouseMode.Checked = enabled;
        if (enabled) gameMouse.Start();
        else gameMouse.Stop();
    }
    private void MouseModeFailed(Win32Exception error)
    {
        AutoMouseMode.IsChecked = false;
        trayMouseMode.Checked = false;
        Report("游戏鼠标自动穿透已停用：" + error.Message);
    }
    private void MouseModeClick(object sender, RoutedEventArgs e) => SetMouseMode(AutoMouseMode.IsChecked == true);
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
        if (!e.Handled && e.Key == Key.Escape && SettingsPage.Visibility == Visibility.Visible)
        {
            ShowSettings(false);
            e.Handled = true;
        }
    }
    private void RefreshList()
    {
        if(NoteList==null) return;
        var query=SearchBox.Text.Trim();
        var matches = query.Length == 0 ? notes : notes.Where(note => note.PlainText.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        var rows=matches
            .OrderByDescending(n=>n.Data.Modified).Select(n=>new NoteCard(n)).ToArray();
        NoteList.ItemsSource=rows;
        SearchHint.Visibility=query.Length==0 ? Visibility.Visible : Visibility.Collapsed;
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
    private void DeleteNote(Window2 note)
    {
        if(MessageBox.Show("删除这张便签？", "Stick It", MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        notes.Remove(note); note.DisposeWindow(); OnNotesChanged();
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
    private void OpenCard(object sender,RoutedEventArgs e)=>((Window2)((Button)sender).Tag).Open(edit:true);
    private void DeleteCard(object sender,RoutedEventArgs e) { var menu=(ContextMenu)((MenuItem)sender).Parent; DeleteNote((Window2)((Button)menu.PlacementTarget).Tag); }
    private void SaveClick(object sender,RoutedEventArgs e)=>Save();
    private void ExitClick(object sender,RoutedEventArgs e)=>ExitApp();
}

public sealed class NoteCard
{
    public Window2 Note { get; }
    public Brush Background=>Note.PaperBrush;
    public string Time=>Note.Data.Modified.ToString("H:mm");
    public FlowDocument Preview { get; }
    public NoteCard(Window2 note)
    {
        Note=note;
        Preview = note.CreatePreview();
    }
}
