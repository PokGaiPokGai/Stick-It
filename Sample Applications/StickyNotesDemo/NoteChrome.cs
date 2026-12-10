using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace StickyNotesDemo;

internal sealed class NoteChrome : Grid
{
    internal const double BarHeight = 28;
    internal const double Corner = 10;
    private static readonly IEasingFunction SheetEase = CreateSheetEase();
    private static readonly DependencyProperty RevealProperty = DependencyProperty.Register(
        "Reveal", typeof(double), typeof(NoteChrome),
        new PropertyMetadata(0d, (d, _) => ((NoteChrome)d).UpdateSurface()));
    private static readonly DependencyProperty SheetProgressProperty = DependencyProperty.Register(
        "SheetProgress", typeof(double), typeof(NoteChrome),
        new PropertyMetadata(0d, (d, _) => ((NoteChrome)d).UpdateSurface()));

    internal readonly record struct SheetTransition(
        double StartTop, double StartBottom,
        double EndTop, double EndBottom,
        double StartPaperOffset, double EndPaperOffset,
        double StartReveal, double EndReveal,
        bool EndEditing,
        Action Completed,
        Action<double> OnProgress = null);

    private readonly RectangleGeometry outline = new() { RadiusX = Corner, RadiusY = Corner };
    private readonly RectangleGeometry paperClip = new() { RadiusX = Corner, RadiusY = Corner };
    private readonly TranslateTransform paperTransform = new();
    private readonly TranslateTransform headerTransform = new();
    private readonly TranslateTransform footerTransform = new();
    private readonly Border paper;
    private readonly FrameworkElement header, footer;
    private readonly RowDefinition topRow = new(), bottomRow = new();
    private AnimationClock transition;
    private SheetTransition? activeSheet;
    private bool suppressSurfaceUpdate;
    internal bool BarsVisible => header.Visibility == Visibility.Visible;
    internal bool IsHeightAnimating => activeSheet != null;
    internal bool TargetEditing => activeSheet?.EndEditing ?? BarsVisible;
    internal double SlotHeight => topRow.Height.Value;
    internal double PaperOffsetY => paperTransform.Y;
    internal Rect SurfaceBounds => outline.Rect;
    internal double CurrentReveal => activeSheet is { } sheet
        ? Lerp(sheet.StartReveal, sheet.EndReveal, (double)GetValue(SheetProgressProperty))
        : (double)GetValue(RevealProperty);

    private static IEasingFunction CreateSheetEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static double Lerp(double from, double to, double t) => from + (to - from) * t;

    internal NoteChrome(Border paper, FrameworkElement header, FrameworkElement footer)
    {
        this.paper = paper;
        this.header = header;
        this.footer = footer;
        paper.RenderTransform = paperTransform;
        header.RenderTransform = headerTransform;
        footer.RenderTransform = footerTransform;
        RowDefinitions.Add(topRow);
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(bottomRow);
        SetRow(paper, 1);
        Children.Add(paper);
        AddControls(header, VerticalAlignment.Top);
        AddControls(footer, VerticalAlignment.Bottom);
        SetSlotHeight(BarHeight);
    }

    private void AddControls(FrameworkElement controls, VerticalAlignment alignment)
    {
        controls.Visibility = Visibility.Hidden;
        controls.VerticalAlignment = alignment;
        var slot = new Grid { ClipToBounds = true, Clip = outline };
        slot.Children.Add(controls);
        SetRowSpan(slot, 3);
        Children.Add(slot);
    }

    internal void SetSlotHeight(double height)
    {
        if (SlotHeight == height) return;
        topRow.Height = bottomRow.Height = new GridLength(height);
        header.Height = footer.Height = height;
        UpdateSurface();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateSurface();
    }

    // Draw one continuous sheet. Its outline clips the fixed controls and
    // defines mouse input while the document keeps its own layout.
    protected override void OnRender(DrawingContext dc) => dc.DrawGeometry(Background, null, outline);
    internal bool ContainsSurface(Point point) => outline.FillContains(point);

    private void UpdateSurface()
    {
        if (suppressSurfaceUpdate) return;
        if (activeSheet is { } sheet)
        {
            var t = (double)GetValue(SheetProgressProperty);
            var top = Lerp(sheet.StartTop, sheet.EndTop, t);
            var bottom = Lerp(sheet.StartBottom, sheet.EndBottom, t);
            var reveal = Lerp(sheet.StartReveal, sheet.EndReveal, t);
            var paperOffset = Lerp(sheet.StartPaperOffset, sheet.EndPaperOffset, t);

            outline.Rect = new Rect(0, top, RenderSize.Width, Math.Max(0, bottom - top));
            paperTransform.Y = paperOffset;

            var barInset = reveal * SlotHeight;
            var clipTop = top + barInset - SlotHeight - paperOffset;
            var clipBottom = bottom - barInset - SlotHeight - paperOffset;
            var clipRadius = (1 - reveal) * Corner;
            paperClip.RadiusX = paperClip.RadiusY = clipRadius;
            paperClip.Rect = new Rect(0, clipTop, RenderSize.Width, Math.Max(0, clipBottom - clipTop));
            paper.Clip = paperClip;

            headerTransform.Y = top - (1 - reveal) * SlotHeight;
            footerTransform.Y = bottom - RenderSize.Height + (1 - reveal) * SlotHeight;

            if (Math.Abs(sheet.EndReveal - sheet.StartReveal) > 0.001)
            {
                header.Opacity = footer.Opacity = sheet.EndReveal > sheet.StartReveal
                    ? Math.Clamp(t * 1.6, 0, 1)
                    : Math.Clamp((1 - t) * 1.4, 0, 1);
            }
            else
            {
                header.Opacity = footer.Opacity = 1;
            }
            sheet.OnProgress?.Invoke(t);
            return;
        }

        paperTransform.Y = 0;
        headerTransform.Y = 0;
        footerTransform.Y = 0;
        paper.Clip = null;
        header.Opacity = footer.Opacity = 1;

        double inset = SlotHeight * (1 - (double)GetValue(RevealProperty));
        outline.Rect = new Rect(0, inset, RenderSize.Width, Math.Max(0, RenderSize.Height - 2 * inset));
    }

    internal void CancelTransition(bool updateSurface = true)
    {
        if (transition == null && activeSheet == null) return;
        var currentReveal = CurrentReveal;
        suppressSurfaceUpdate = true;
        try
        {
            transition = null;
            activeSheet = null;
            ApplyAnimationClock(RevealProperty, null);
            ApplyAnimationClock(SheetProgressProperty, null);
            SetValue(RevealProperty, currentReveal);
            SetValue(SheetProgressProperty, 0d);
        }
        finally
        {
            suppressSurfaceUpdate = false;
        }
        if (updateSurface) UpdateSurface();
    }

    internal void AnimateSheet(SheetTransition sheet, double durationMs)
    {
        CancelTransition(updateSurface: false);
        activeSheet = sheet;
        var showBars = sheet.StartReveal > 0.001 || sheet.EndReveal > 0.001;
        header.IsHitTestVisible = footer.IsHitTestVisible = sheet.EndEditing;
        header.Visibility = footer.Visibility = showBars ? Visibility.Visible : Visibility.Hidden;

        void Finish()
        {
            var completed = activeSheet?.Completed;
            suppressSurfaceUpdate = true;
            try
            {
                activeSheet = null;
                transition = null;
                ApplyAnimationClock(SheetProgressProperty, null);
                SetValue(SheetProgressProperty, 0d);
                SetValue(RevealProperty, sheet.EndEditing ? 1d : 0d);
                header.IsHitTestVisible = footer.IsHitTestVisible = sheet.EndEditing;
                header.Visibility = footer.Visibility = sheet.EndEditing ? Visibility.Visible : Visibility.Hidden;
                // Keep current clip/outline frozen until completed commits the
                // shrunk HWND size, preventing a 1-frame full-height flash.
                completed?.Invoke();
            }
            finally
            {
                suppressSurfaceUpdate = false;
            }
            UpdateSurface();
        }

        var animation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = SheetEase
        };
        var clock = animation.CreateClock();
        clock.Completed += (_, _) =>
        {
            if (transition != clock) return;
            Finish();
        };
        transition = clock;
        ApplyAnimationClock(SheetProgressProperty, clock);
        UpdateSurface();
    }

    internal void SetEditing(bool editing, bool animate, Action completed = null)
    {
        if (activeSheet != null) CancelTransition(updateSurface: !animate);
        var from = (double)GetValue(RevealProperty);
        double to = editing ? 1 : 0;
        header.IsHitTestVisible = footer.IsHitTestVisible = editing;
        if (editing) header.Visibility = footer.Visibility = Visibility.Visible;

        void Finish()
        {
            SetValue(RevealProperty, to);
            ApplyAnimationClock(RevealProperty, null);
            transition = null;
            if (!editing) header.Visibility = footer.Visibility = Visibility.Hidden;
            completed?.Invoke();
        }

        if (!animate || from == to)
        {
            Finish();
            return;
        }

        var slide = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(150 * Math.Abs(to - from)))
            { DecelerationRatio = 0.5 }.CreateClock();
        slide.Completed += (_, _) =>
        {
            if (transition != slide) return;
            Finish();
        };
        transition = slide;
        ApplyAnimationClock(RevealProperty, slide);
    }
}
