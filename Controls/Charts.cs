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

    private static readonly Brush SubBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x99, 0xC7, 0xD8, 0xD6)));
    private static readonly Pen TickPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x24, 0x33, 0x35)), 1.0));
    private static readonly Pen MajorTickPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x42, 0x5B, 0x5E)), 1.25));
    private static readonly Brush DotBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x2C, 0x3E, 0x40)));
    private static readonly Pen DividerPen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xCC, 0x0A, 0x11, 0x13)), 1.2));
    private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

    // 弧面光影：左上光源的径向渐变（高光 → 透明 → 右下压暗）。
    // 绝对坐标，按实际尺寸缓存；不冻结在静态字段里是因为位置依赖控件大小。
    private RadialGradientBrush? _lightBrush;
    private double _lightKey = -1;

    private RadialGradientBrush LightBrush(double cx, double cy, double r)
    {
        double key = cx * 10000 + cy * 100 + r;
        if (_lightBrush != null && Math.Abs(_lightKey - key) < 1e-6) return _lightBrush;
        var b = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = new Point(cx - r * 0.40, cy - r * 0.42),
            GradientOrigin = new Point(cx - r * 0.40, cy - r * 0.42),
            RadiusX = r * 1.55,
            RadiusY = r * 1.55
        };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF), 0.00));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 0.38));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0.60));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0x00, 0x00, 0x00), 0.86));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x52, 0x00, 0x00, 0x00), 1.00));
        b.Freeze();
        _lightBrush = b;
        _lightKey = key;
        return b;
    }

    private static readonly Pen InnerRimPen =
        Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF)), 0.8));

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        double cx = w / 2, cy = h / 2;
        double R = Math.Min(w, h) / 2;
        double outer = R - 6;                     // 外圈给刻度留 6px
        if (outer < 8) outer = R - 1;
        double thickness = outer * 0.30;
        double inner = outer - thickness;
        if (inner <= 1) inner = outer * 0.55;

        // 环带背后垫一层很淡的深色柔边，让环从面板底色上浮起来一点
        if (w >= 24 && h >= 24)
        {
            var halo = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                Center = new Point(cx, cy + R * 0.12),
                GradientOrigin = new Point(cx, cy + R * 0.12),
                RadiusX = R * 1.08,
                RadiusY = R * 1.08
            };
            halo.GradientStops.Add(new GradientStop(Color.FromArgb(0x66, 0x00, 0x00, 0x00), 0.45));
            halo.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x00, 0x00, 0x00), 1.0));
            halo.Freeze();
            dc.DrawEllipse(halo, null, new Point(cx, cy + R * 0.12), R * 1.08, R * 1.08);
        }

        // 外圈刻度：48 格，每 6 格（45°）一根更长更亮的主刻度
        for (int i = 0; i < 48; i++)
        {
            bool major = i % 6 == 0;
            double r1 = R - 0.6, r2 = major ? R - 4.6 : R - 2.6;
            dc.DrawLine(major ? MajorTickPen : TickPen,
                Polar(cx, cy, r1, i * 7.5), Polar(cx, cy, r2, i * 7.5));
        }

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

        // 内侧点状装饰圈（在轨道内缘往里缩 4px）
        double dotR = inner - 4;
        if (dotR > 4)
        {
            for (int i = 0; i < 24; i++)
            {
                dc.DrawEllipse(DotBrush, null, Polar(cx, cy, dotR, i * 15.0), 0.7, 0.7);
            }
        }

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
            // 左上打一束柔和径向光：高光→透明→右下压暗，纯色弧有了明暗层次
            dc.DrawGeometry(LightBrush(cx, cy, R), null, geo);
        }

        // 内缘一道极细的边光：让环带看起来有厚度，不抢颜色
        if (_arcs.Count > 0 && g > 0.02)
        {
            var rim = new StreamGeometry();
            using (var ctx = rim.Open())
            {
                ctx.BeginFigure(new Point(cx + inner, cy), false, false);
                ctx.ArcTo(new Point(cx, cy + inner), new Size(inner, inner), 0, false, SweepDirection.Clockwise, true, false);
                ctx.ArcTo(new Point(cx - inner, cy), new Size(inner, inner), 0, false, SweepDirection.Clockwise, true, false);
                ctx.ArcTo(new Point(cx, cy - inner), new Size(inner, inner), 0, false, SweepDirection.Clockwise, true, false);
                ctx.ArcTo(new Point(cx + inner, cy), new Size(inner, inner), 0, false, SweepDirection.Clockwise, true, false);
            }
            rim.Freeze();
            dc.DrawGeometry(null, InnerRimPen, rim);
        }

        // 段间接缝（多段时才画；小段太窄就不画，免得把它整段吃掉）
        if (g >= 0.999 && _arcs.Count > 1)
        {
            foreach (var arc in _arcs)
            {
                if (arc.Sweep < 2.5 || arc.Sweep > 357.5) continue;
                dc.DrawLine(DividerPen, Polar(cx, cy, outer, arc.From), Polar(cx, cy, inner, arc.From));
            }
        }

        // centre text：按内圈可用宽度自动缩字号，长数字（如 553.5 KB）不会再压到环上
        double maxTextW = Math.Max(12, (inner - 3) * 2);
        double font = Math.Max(8, outer * 0.38);
        FormattedText Make(string t, Typeface tf, double size, Brush brush) => new(
            t, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            tf, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var ft1 = Make(_centerText, ChartFonts.SemiBold, font, Brushes.White);
        while (ft1.Width > maxTextW && font > 6.5)
        {
            font -= 0.5;
            ft1 = Make(_centerText, ChartFonts.SemiBold, font, Brushes.White);
        }

        bool hasSub = !string.IsNullOrEmpty(_centerSub);
        double subSize = Math.Max(6.5, outer * 0.20);
        FormattedText? ft2 = hasSub ? Make(_centerSub, ChartFonts.Normal, subSize, SubBrush) : null;
        while (ft2 != null && ft2.Width > maxTextW && subSize > 6)
        {
            subSize -= 0.5;
            ft2 = Make(_centerSub, ChartFonts.Normal, subSize, SubBrush);
        }

        double totalH = ft1.Height + (ft2?.Height ?? 0) - (ft2 != null ? 1 : 0);
        double top = cy - totalH / 2;
        dc.DrawText(ft1, new Point(cx - ft1.Width / 2, top));
        if (ft2 != null)
            dc.DrawText(ft2, new Point(cx - ft2.Width / 2, top + ft1.Height - 1));
    }

    private static Point Polar(double cx, double cy, double r, double deg) =>
        new(cx + r * Math.Cos(deg * Math.PI / 180), cy + r * Math.Sin(deg * Math.PI / 180));
}
