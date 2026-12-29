using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;

namespace ImgZip.Controls;

/// <summary>共享字体字段。注意：Typeface 的 4 参构造只接受 FontFamily，不接受 string。</summary>
internal static class ChartFonts
{
    internal static readonly Typeface SemiBold =
        new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    internal static readonly Typeface Normal =
        new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
}

public sealed record DonutSegment(string Label, double Value, Brush Fill);

public sealed record LegendItem(string Label, string ValueText, Brush Fill, Brush? ValueBrush = null);


/// <summary>环形构成图：数据从 0 生长到目标占比，中心显示总量文字。</summary>
public sealed class DonutChart : FrameworkElement
{
    private readonly record struct Arc(double From, double Sweep, Brush Fill);

    private List<Arc> _arcs = new();
    private double _total;
    private string _centerText = "—";
    private string _centerSub = "";

    public static readonly DependencyProperty TrackBrushProperty =
        DependencyProperty.Register(nameof(TrackBrush), typeof(Brush), typeof(DonutChart),
            new PropertyMetadata(new SolidColorBrush(Color.FromArgb(0xFF, 0x16, 0x21, 0x21))));

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public void SetData(IEnumerable<DonutSegment> segments, string centerText, string centerSub, bool animate = false)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var list = segments.Where(s => s.Value > 0).ToList();
        _total = list.Sum(s => s.Value);
        _centerText = centerText;
        _centerSub = centerSub;

        var arcs = new List<Arc>();
        // 段间不留缝：赤红隐藏段常只有 3-5°，留缝会把它整段吃掉。
        // 接缝处相邻两段共享一条径向边，实测干净；环形上的“凸起”曾来自面板高光带，已从面板移除。
        double start = -90.0;
        foreach (var s in list)
        {
            double sweep = _total > 0 ? s.Value / _total * 360.0 : 0;
            arcs.Add(new Arc(start, sweep, s.Fill));
            start += sweep;
        }
        _arcs = arcs;

        if (animate && IsVisible)
        {
            var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(520))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(GrowProperty, anim);
        }
        else
        {
            BeginAnimation(GrowProperty, null);
            SetValue(GrowProperty, 1.0);
        }
        InvalidateVisual();
    }

    private static readonly DependencyProperty GrowProperty =
        DependencyProperty.Register("Grow", typeof(double), typeof(DonutChart),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, OnGrowChanged));

    private static void OnGrowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((DonutChart)d).InvalidateVisual();

    private double Grow => (double)GetValue(GrowProperty);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        double cx = w / 2, cy = h / 2;
        double outer = Math.Min(w, h) / 2 - 1;
        double thickness = outer * 0.30;
        double inner = outer - thickness;
        if (inner <= 1) inner = outer * 0.55;

        // track：与数据段同一带（outer→inner 的填充环）。
        // 以前用描边画笔，外径比数据段宽半个笔宽，接缝处会从段边缘戳出一点——看着就是“凸起”。
        var track = new StreamGeometry();
        using (var ctx = track.Open())
        {
            ctx.BeginFigure(new Point(cx + outer, cy), true, true);
            ctx.ArcTo(new Point(cx, cy + outer), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(cx - outer, cy), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(cx, cy - outer), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(cx + outer, cy), new Size(outer, outer), 0, false, SweepDirection.Clockwise, true, false);
            ctx.LineTo(new Point(cx + inner, cy), true, false);
            ctx.ArcTo(new Point(cx, cy - inner), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, false);
            ctx.ArcTo(new Point(cx, cy + inner), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, false);
            ctx.ArcTo(new Point(cx + inner, cy), new Size(inner, inner), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        track.Freeze();
        dc.DrawGeometry(TrackBrush, null, track);

        // growth sweep
        double g = Math.Clamp(Grow, 0, 1);

        foreach (var arc in _arcs)
        {
            double from = arc.From, sweep = arc.Sweep * g;
            if (sweep <= 0.01) continue;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                Point p1 = Polar(cx, cy, outer, from);
                Point p2 = Polar(cx, cy, inner, from);
                Point p3 = Polar(cx, cy, outer, from + sweep);
                Point p4 = Polar(cx, cy, inner, from + sweep);

                ctx.BeginFigure(p1, true, true);
                ctx.ArcTo(p3, new Size(outer, outer), 0, sweep > 180, SweepDirection.Clockwise, true, false);
                ctx.LineTo(p4, true, false);
                ctx.ArcTo(p2, new Size(inner, inner), 0, sweep > 180, SweepDirection.Counterclockwise, true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(arc.Fill, null, geo);
        }

        // centre text
        var ft1 = new FormattedText(
            _centerText, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            ChartFonts.SemiBold,
            Math.Max(8, outer * 0.42), Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft1, new Point(cx - ft1.Width / 2, cy - ft1.Height / 2 - (_centerSub.Length > 0 ? 3 : 0)));

        if (!string.IsNullOrEmpty(_centerSub))
        {
            var ft2 = new FormattedText(
                _centerSub, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                ChartFonts.Normal,
                Math.Max(7, outer * 0.24), new SolidColorBrush(Color.FromArgb(0x99, 0xC7, 0xD8, 0xD6)),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft2, new Point(cx - ft2.Width / 2, cy + ft1.Height / 2));
        }
    }

    private static Point Polar(double cx, double cy, double r, double deg) =>
        new(cx + r * Math.Cos(deg * Math.PI / 180), cy + r * Math.Sin(deg * Math.PI / 180));
}
