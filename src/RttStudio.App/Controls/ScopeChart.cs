using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using RttStudio.App.ViewModels;

namespace RttStudio.App.Controls;

/// <summary>
/// Live, zero-dependency scope surface. Wheel zooms the time window, left drag
/// pans into history (and pauses the plot), double click returns to live.
/// </summary>
public sealed class ScopeChart : FrameworkElement
{
    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model), typeof(ChartViewModel), typeof(ScopeChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnModelChanged));

    private ChartViewModel? _attached;
    private Point? _hover;
    private bool _dragging;
    private double _lastDragX;

    public ScopeChart()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
        SnapsToDevicePixels = true;
    }

    public ChartViewModel? Model
    {
        get => (ChartViewModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (ScopeChart)d;
        if (chart._attached != null) chart._attached.Changed -= chart.OnChartChanged;
        chart._attached = e.NewValue as ChartViewModel;
        if (chart._attached != null) chart._attached.Changed += chart.OnChartChanged;
        chart._hover = null;
        chart.InvalidateVisual();
    }

    private void OnChartChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (Model == null) return;
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        ScopeChartRenderer.Draw(drawingContext, Model, RenderSize, ppd, _hover, export: false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Model == null) return;
        var p = e.GetPosition(this);
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            var plot = ScopeChartRenderer.GetPlotRect(RenderSize, false);
            var dx = p.X - _lastDragX;
            _lastDragX = p.X;
            // Drag to the right -> content follows the pointer -> look further into the past.
            Model.PanBy(-dx / Math.Max(1, plot.Width) * Model.WindowSeconds);
            _hover = null;
        }
        else
        {
            _dragging = false;
            _hover = ScopeChartRenderer.GetPlotRect(RenderSize, false).Contains(p) ? p : null;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_dragging) return;
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Model == null) return;
        if (e.ClickCount == 2)
        {
            Model.ReturnToLive();
            _dragging = false;
            ReleaseMouseCapture();
            Cursor = Cursors.Cross;
            e.Handled = true;
            return;
        }
        var p = e.GetPosition(this);
        if (!ScopeChartRenderer.GetPlotRect(RenderSize, false).Contains(p)) return;
        _dragging = true;
        _lastDragX = p.X;
        _hover = null;
        Cursor = Cursors.SizeWE;
        CaptureMouse();
        Focus();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        Cursor = Cursors.Cross;
        _hover = e.GetPosition(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
        Cursor = Cursors.Cross;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Model == null) return;
        Model.ZoomBy(e.Delta > 0 ? 0.82 : 1 / 0.82);
        var p = e.GetPosition(this);
        _hover = ScopeChartRenderer.GetPlotRect(RenderSize, false).Contains(p) ? p : null;
        InvalidateVisual();
        e.Handled = true;
    }
}
