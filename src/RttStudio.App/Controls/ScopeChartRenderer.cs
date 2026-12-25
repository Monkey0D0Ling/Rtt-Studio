using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RttStudio.App.ViewModels;

namespace RttStudio.App.Controls;

/// <summary>
/// Draws the oscilloscope-style plot for both the live control and exported PNG files.
/// Keeping one renderer means the exported image always matches what is on screen.
/// </summary>
public static class ScopeChartRenderer
{
    private static readonly Brush Background = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush Ink = Freeze(Color.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly Brush Muted = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Brush Faint = Freeze(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly Brush GridBrush = Freeze(Color.FromRgb(0xE8, 0xEE, 0xF6));
    private static readonly Brush AxisBrush = Freeze(Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly Brush ZeroBrush = Freeze(Color.FromRgb(0xD5, 0xDE, 0xEA));
    private static readonly Brush TooltipBg = Freeze(Color.FromArgb(0xF5, 0x0F, 0x17, 0x2A));
    private static readonly Brush White = Brushes.White;
    private static readonly Typeface UiTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    internal static Rect GetPlotRect(Size size, bool export)
    {
        if (export)
        {
            var left = Math.Min(84.0, size.Width * 0.13);
            return new Rect(left, 98, Math.Max(10, size.Width - left - 34), Math.Max(10, size.Height - 98 - 64));
        }
        var axisLeft = size.Width < 560 ? 48.0 : 62.0;
        return new Rect(axisLeft, 18, Math.Max(10, size.Width - axisLeft - 16), Math.Max(10, size.Height - 18 - 36));
    }

    public static void ExportPng(ChartViewModel model, string path, string title)
    {
        const int width = 1600;
        const int height = 900;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            Draw(dc, model, new Size(width, height), 1.0, null, true);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    public static void Draw(DrawingContext dc, ChartViewModel model, Size size, double pixelsPerDip, Point? hover, bool export = false)
    {
        if (size.Width < 40 || size.Height < 40) return;

        if (export)
        {
            dc.DrawRectangle(Background, null, new Rect(size));
            DrawExportHeader(dc, model, size, pixelsPerDip);
        }

        var plot = GetPlotRect(size, export);
        var window = Math.Max(0.001, model.WindowSeconds);
        var viewEnd = model.ViewEndTime;
        var viewStart = viewEnd - window;
        dc.DrawRectangle(Background, null, plot);

        var visibleSeries = model.Series.Where(s => s.IsVisible).ToList();
        var range = ComputeRange(visibleSeries, viewStart, viewEnd, out var hasPoints);
        var step = NiceStep((range.Max - range.Min) / 5.0);
        var low = Math.Floor(range.Min / step) * step;
        var high = Math.Ceiling(range.Max / step) * step;
        if (high <= low) high = low + step;

        var gridPen = new Pen(GridBrush, 1); gridPen.Freeze();
        var axisPen = new Pen(AxisBrush, 1); axisPen.Freeze();
        var zeroPen = new Pen(ZeroBrush, 1); zeroPen.Freeze();

        // Horizontal ticks and labels.
        var tickCount = 0;
        for (var value = low; value <= high + step * 0.25 && tickCount < 16; value += step, tickCount++)
        {
            var y = Y(value, low, high, plot);
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var label = FormatAxis(value, step);
            var ft = Text(label, export ? 14 : 11, Muted, pixelsPerDip, mono: true);
            ft.TextAlignment = TextAlignment.Right;
            ft.MaxTextWidth = plot.Left - 12;
            dc.DrawText(ft, new Point(0, y - ft.Height / 2));
        }

        // Vertical ticks: -window ... 0 seconds, relative to the right edge.
        const int xSegments = 4;
        for (var i = 0; i <= xSegments; i++)
        {
            var x = plot.Left + plot.Width * i / xSegments;
            dc.DrawLine(i == 0 || i == xSegments ? axisPen : gridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var relative = -window * (1.0 - (double)i / xSegments);
            var label = i == xSegments ? "现在" : FormatRelative(relative, window);
            var ft = Text(label, export ? 14 : 11, Muted, pixelsPerDip, mono: true);
            ft.TextAlignment = i == 0 ? TextAlignment.Left : i == xSegments ? TextAlignment.Right : TextAlignment.Center;
            ft.MaxTextWidth = 110;
            var tx = i == 0 ? x : i == xSegments ? x - ft.MaxTextWidth : x - ft.MaxTextWidth / 2;
            dc.DrawText(ft, new Point(tx, plot.Bottom + 9));
        }

        dc.DrawLine(axisPen, new Point(plot.Left, plot.Bottom), new Point(plot.Right, plot.Bottom));

        if (low < 0 && high > 0)
        {
            var zeroY = Y(0, low, high, plot);
            var dash = new Pen(ZeroBrush, 1) { DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0) };
            dash.Freeze();
            dc.DrawLine(dash, new Point(plot.Left, zeroY), new Point(plot.Right, zeroY));
        }

        var drawList = new List<(ChartSeriesViewModel Series, int First, int Last)>();
        foreach (var series in visibleSeries)
        {
            var points = series.Samples;
            if (points.Count == 0) continue;
            var first = LowerBound(points, viewStart);
            var after = LowerBound(points, viewEnd + 1e-9);
            if (after <= first) continue;
            drawList.Add((series, first, after));

            dc.PushClip(new RectangleGeometry(plot));
            DrawSeries(dc, series, points, first, after, viewStart, window, low, high, plot, export);
            dc.Pop();
        }

        if (!hasPoints || drawList.Count == 0)
        {
            DrawEmptyMessage(dc, model, plot, pixelsPerDip, export);
        }

        if (!export && hover is { } p && plot.Contains(p))
        {
            DrawHover(dc, model, drawList, plot, viewStart, window, low, high, p, pixelsPerDip);
        }
    }

    private static void DrawSeries(DrawingContext dc, ChartSeriesViewModel series, List<ChartPoint> points, int first, int last,
        double viewStart, double window, double low, double high, Rect plot, bool export)
    {
        var count = last - first;
        var thickness = export ? 2.6 : 2.0;
        var pen = new Pen(series.Brush, thickness) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            var x0 = plot.Left + (points[first].Elapsed - viewStart) / window * plot.Width;
            var y0 = Y(points[first].Value, low, high, plot);
            ctx.BeginFigure(new Point(x0, y0), false, false);
            if (count > plot.Width * 1.6)
            {
                // Downsample dense data into per-pixel vertical extents; shape is preserved,
                // while rendering cost stays bounded even at very high RTT rates.
                var bucketWidth = Math.Max(1.0, plot.Width / Math.Max(1.0, count / 2.0));
                var currentBucket = -1;
                var bucketMin = double.NaN;
                var bucketMax = double.NaN;
                var bucketX = 0.0;
                for (var i = first; i < last; i++)
                {
                    var x = plot.Left + (points[i].Elapsed - viewStart) / window * plot.Width;
                    var b = (int)Math.Floor((x - plot.Left) / bucketWidth);
                    if (b != currentBucket)
                    {
                        if (currentBucket >= 0)
                        {
                            ctx.LineTo(new Point(bucketX, Y(bucketMax, low, high, plot)), true, true);
                            ctx.LineTo(new Point(bucketX, Y(bucketMin, low, high, plot)), true, true);
                        }
                        currentBucket = b;
                        bucketX = x;
                        bucketMin = points[i].Value;
                        bucketMax = points[i].Value;
                    }
                    else
                    {
                        if (points[i].Value < bucketMin) bucketMin = points[i].Value;
                        if (points[i].Value > bucketMax) bucketMax = points[i].Value;
                    }
                }
                if (currentBucket >= 0)
                {
                    ctx.LineTo(new Point(bucketX, Y(bucketMax, low, high, plot)), true, true);
                    ctx.LineTo(new Point(bucketX, Y(bucketMin, low, high, plot)), true, true);
                }
            }
            else
            {
                for (var i = first + 1; i < last; i++)
                {
                    var x = plot.Left + (points[i].Elapsed - viewStart) / window * plot.Width;
                    ctx.LineTo(new Point(x, Y(points[i].Value, low, high, plot)), true, true);
                }
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);

        if (count == 1)
        {
            var x = plot.Left + (points[first].Elapsed - viewStart) / window * plot.Width;
            var y = Y(points[first].Value, low, high, plot);
            dc.DrawEllipse(White, pen, new Point(x, y), 3.5, 3.5);
        }
    }

    private static void DrawEmptyMessage(DrawingContext dc, ChartViewModel model, Rect plot, double ppd, bool export)
    {
        var allHidden = model.Series.Count > 0 && model.Series.All(s => !s.IsVisible);
        var title = allHidden ? "所有曲线均已隐藏" : "等待可解析的数值数据…";
        var sub = allHidden
            ? "在右侧图例中勾选曲线即可重新显示"
            : "每帧支持  12.3  ·  1,2,3  ·  1 2 3  ·  temp=24 hum=63";
        var titleFt = Text(title, export ? 24 : 16, Ink, ppd, bold: true);
        titleFt.TextAlignment = TextAlignment.Center;
        var subFt = Text(sub, export ? 16 : 12, Muted, ppd);
        subFt.TextAlignment = TextAlignment.Center;
        var cy = plot.Top + plot.Height / 2;
        dc.DrawText(titleFt, new Point(plot.Left + (plot.Width - titleFt.Width) / 2, cy - 24));
        dc.DrawText(subFt, new Point(plot.Left + (plot.Width - subFt.Width) / 2, cy + 8));
    }

    private static void DrawHover(DrawingContext dc, ChartViewModel model, List<(ChartSeriesViewModel Series, int First, int Last)> drawList,
        Rect plot, double viewStart, double window, double low, double high, Point hover, double ppd)
    {
        var hoverTime = viewStart + (hover.X - plot.Left) / plot.Width * window;
        var entries = new List<(ChartSeriesViewModel Series, ChartPoint Point)>();
        foreach (var (series, _, last) in drawList)
        {
            var points = series.Samples;
            if (points.Count == 0) continue;
            var idx = LowerBound(points, hoverTime);
            ChartPoint best;
            if (idx >= points.Count) best = points[^1];
            else if (idx == 0) best = points[0];
            else best = (hoverTime - points[idx - 1].Elapsed) <= (points[idx].Elapsed - hoverTime) ? points[idx - 1] : points[idx];
            if (best.Elapsed > model.ViewEndTime) continue;
            entries.Add((series, best));
        }
        if (entries.Count == 0) return;

        var dash = new Pen(AxisBrush, 1) { DashStyle = new DashStyle(new[] { 3.0, 3.0 }, 0) };
        dash.Freeze();
        dc.DrawLine(dash, new Point(hover.X, plot.Top), new Point(hover.X, plot.Bottom));

        var markerPen = new Pen(AxisBrush, 1);
        markerPen.Freeze();
        foreach (var (series, point) in entries)
        {
            var px = plot.Left + (point.Elapsed - viewStart) / window * plot.Width;
            var py = Y(point.Value, low, high, plot);
            dc.DrawEllipse(White, markerPen, new Point(px, py), 4.5, 4.5);
            var fill = new SolidColorBrush(series.Color); fill.Freeze();
            dc.DrawEllipse(fill, null, new Point(px, py), 2.6, 2.6);
        }

        // Tooltip
        var relative = hoverTime - model.ViewEndTime;
        var header = $"t {relative:0.00} s   ·   {model.ReviewStatusText}";
        var headerFt = Text(header, 11, Faint, ppd, mono: true);
        var rows = entries.Select(e => (e.Series.Name, ChartViewModel.FormatValue(e.Point.Value))).ToList();
        var nameTexts = new List<FormattedText>();
        var valueTexts = new List<FormattedText>();
        foreach (var (name, value) in rows)
        {
            nameTexts.Add(Text(Truncate(name, 22), 12, White, ppd, bold: true));
            valueTexts.Add(Text(value, 12, White, ppd, mono: true));
        }
        var maxValue = valueTexts.Count == 0 ? 0 : valueTexts.Max(t => t.Width);
        var maxName = nameTexts.Count == 0 ? 0 : nameTexts.Max(t => t.Width);
        var tipWidth = Math.Max(158, Math.Max(headerFt.Width, 30 + maxName + 20 + maxValue) + 24);
        var lineH = 20.0;
        var tipHeight = 14 + headerFt.Height + 5 + rows.Count * lineH + 8;
        var tx = hover.X + 16;
        if (tx + tipWidth > plot.Right - 3) tx = hover.X - 16 - tipWidth;
        tx = Math.Max(plot.Left + 3, Math.Min(tx, plot.Right - tipWidth - 3));
        var ty = plot.Top + 10;
        if (ty + tipHeight > plot.Bottom - 2) ty = Math.Max(plot.Top + 3, plot.Bottom - tipHeight - 3);
        var rect = new Rect(tx, ty, tipWidth, tipHeight);
        dc.DrawGeometry(TooltipBg, null, RoundedRect(rect, 9));
        dc.DrawText(headerFt, new Point(tx + 12, ty + 10));
        var rowY = ty + 12 + headerFt.Height + 4;
        for (var i = 0; i < rows.Count; i++)
        {
            var bullet = new SolidColorBrush(entries[i].Series.Color); bullet.Freeze();
            dc.DrawGeometry(bullet, null, RoundedRect(new Rect(tx + 12, rowY + 5, 7, 7), 2));
            dc.DrawText(nameTexts[i], new Point(tx + 25, rowY));
            dc.DrawText(valueTexts[i], new Point(tx + tipWidth - 12 - valueTexts[i].Width, rowY));
            rowY += lineH;
        }
    }

    private static void DrawExportHeader(DrawingContext dc, ChartViewModel model, Size size, double ppd)
    {
        var title = Text($"RTT Studio  /  {model.OwnerTitle}", 23, Ink, ppd, bold: true);
        title.MaxTextWidth = size.Width - 360;
        title.MaxLineCount = 1;
        title.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(title, new Point(32, 22));

        var status = Text($"{model.ReviewStatusText}   ·   时间窗 {model.WindowSeconds:0.##} s   ·   {model.ParsedSummary}", 13, Muted, ppd);
        status.TextAlignment = TextAlignment.Right;
        status.MaxTextWidth = 480;
        status.MaxLineCount = 1;
        dc.DrawText(status, new Point(size.Width - 500, 33));

        var subtitle = Text("J-Link RTT multi-channel scope", 12, Faint, ppd, mono: true);
        dc.DrawText(subtitle, new Point(34, 63));

        var x = 330.0;
        var y = 61.0;
        foreach (var series in model.Series.Where(s => s.IsVisible))
        {
            var label = Text(Truncate(series.Name, 16), 12, Ink, ppd);
            if (x + 38 + label.Width > size.Width - 30) break;
            var pen = new Pen(series.Brush, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            dc.DrawLine(pen, new Point(x, y + 9), new Point(x + 18, y + 9));
            dc.DrawEllipse(series.Brush, null, new Point(x + 9, y + 9), 3, 3);
            dc.DrawText(label, new Point(x + 25, y));
            x += 25 + label.Width + 20;
        }
    }

    private static (double Min, double Max) ComputeRange(List<ChartSeriesViewModel> series, double start, double end, out bool hasPoints)
    {
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        foreach (var s in series)
        {
            var points = s.Samples;
            var first = LowerBound(points, start);
            var last = LowerBound(points, end + 1e-9);
            for (var i = first; i < last; i++)
            {
                var v = points[i].Value;
                if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
        hasPoints = !double.IsInfinity(min);
        if (!hasPoints) return (0, 1);
        if (Math.Abs(max - min) < 1e-12 * Math.Max(1, Math.Abs(max)))
        {
            var pad = Math.Max(Math.Abs(max) * 0.05, 1e-6);
            min -= pad; max += pad;
        }
        var extra = (max - min) * 0.08;
        return (min - extra, max + extra);
    }

    private static double NiceStep(double raw)
    {
        if (!(raw > 0) || double.IsInfinity(raw)) return 1;
        var exp = Math.Floor(Math.Log10(raw));
        var power = Math.Pow(10, exp);
        var frac = raw / power;
        var nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 2.5 ? 2.5 : frac <= 5 ? 5 : 10;
        return nice * power;
    }

    private static string FormatAxis(double value, double step)
    {
        if (Math.Abs(value) < step * 1e-9) value = 0;
        var abs = Math.Abs(value);
        if (abs >= 100000 || (abs > 0 && abs < 0.001))
            return value.ToString("0.###E+0", CultureInfo.InvariantCulture);
        var decimals = 0;
        var s = step;
        while (s < 1 - 1e-9 && decimals < 4) { s *= 10; decimals++; }
        if (Math.Abs(step * Math.Pow(10, decimals) - Math.Round(step * Math.Pow(10, decimals))) > 1e-6) decimals++;
        decimals = Math.Clamp(decimals, 0, 4);
        return value.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    private static string FormatRelative(double relative, double window)
    {
        if (window < 1.5)
            return $"{relative * 1000:0} ms";
        return $"{relative:0.#} s";
    }

    private static double X(double elapsed, double viewStart, double window, Rect plot)
        => plot.Left + (elapsed - viewStart) / window * plot.Width;

    private static double Y(double value, double low, double high, Rect plot)
        => plot.Bottom - (value - low) / (high - low) * plot.Height;

    internal static int LowerBound(List<ChartPoint> points, double elapsed)
    {
        var lo = 0;
        var hi = points.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (points[mid].Elapsed < elapsed) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static FormattedText Text(string text, double size, Brush brush, double ppd, bool bold = false, bool mono = false)
        => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            mono ? MonoTypeface : bold ? UiBoldTypeface : UiTypeface, size, brush, ppd);

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..Math.Max(1, max - 1)] + "…";

    private static Brush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private static Geometry RoundedRect(Rect r, double radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return new RectangleGeometry(r);
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(r.Left + radius, r.Top), true, true);
            c.LineTo(new Point(r.Right - radius, r.Top), true, false);
            c.ArcTo(new Point(r.Right, r.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            c.LineTo(new Point(r.Right, r.Bottom - radius), true, false);
            c.ArcTo(new Point(r.Right - radius, r.Bottom), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            c.LineTo(new Point(r.Left + radius, r.Bottom), true, false);
            c.ArcTo(new Point(r.Left, r.Bottom - radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
            c.LineTo(new Point(r.Left, r.Top + radius), true, false);
            c.ArcTo(new Point(r.Left + radius, r.Top), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }
}
