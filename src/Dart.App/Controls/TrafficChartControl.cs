using Dart.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;

namespace Dart.App.Controls;

public sealed partial class TrafficChartControl : UserControl {
    private readonly Canvas _canvas = new();
    private readonly SeriesVisual[] _series;
    private readonly Line[] _gridLines = [new(), new(), new()];
    private readonly TextBlock[] _yLabels = [new(), new(), new()];
    private int _appliedThemeKey = -1;
    private double _lastW = -1, _lastH = -1, _lastMaxScale = -1;
    private bool _renderedFlatZero, _lastShowDown = true, _lastShowUp = true;

    public bool ShowDownload { get; set; } = true;
    public bool ShowUpload { get; set; } = true;
    public double PeakBytesPerSec { get; private set; }
    internal long SuppressScrollbarJitterUntilTick { get; set; }
    internal bool HasRenderedNonZeroCurveForTest => ActualWidth > 20 && ActualHeight > 20
        && _series[0].HasNonZeroRenderedPoints(ActualHeight) && _series[1].HasNonZeroRenderedPoints(ActualHeight);

    public TrafficChartControl(int capacitySeconds = 60) {
        _series = [new(capacitySeconds, 72, 96), new(capacitySeconds, 64, 86)];
        SetName(this, "Real-time network throughput chart");
        for (var i = 0; i < 3; i++) {
            _gridLines[i].StrokeThickness = 1; if (i < 2) _gridLines[i].StrokeDashArray = new() { 3, 3 };
            (_yLabels[i].FontSize, _yLabels[i].FontFamily) = (10, MonoFontFamily);
            AutomationProperties.SetAccessibilityView(_yLabels[i], AccessibilityView.Raw);
            AddTo(_canvas, _gridLines[i], _yLabels[i]);
        }
        AddTo(_canvas, _series[0].Fill, _series[1].Fill, _series[0].Line, _series[1].Line, _series[0].Dot, _series[1].Dot);
        Content = _canvas;
        SizeChanged += (_, e) => {
            if (_lastW <= 0 || Environment.TickCount64 >= SuppressScrollbarJitterUntilTick
                || Abs(e.NewSize.Width - _lastW) > 20 || Abs(e.NewSize.Height - _lastH) > 1.5) Redraw();
        };
    }

    public void UpdateAccessibleSummary(string summary) => SetName(this, summary);
    public void Reset() { foreach (var s in _series) s.Reset(); PeakBytesPerSec = 0; _renderedFlatZero = false; Redraw(); }
    public void PushSample(long upBytesPerSec, long downBytesPerSec, bool redraw = true) {
        long down = Max(0, downBytesPerSec), up = Max(0, upBytesPerSec);
        if (_renderedFlatZero && down == 0 && up == 0) return;
        _series[0].Push(down); _series[1].Push(up);
        PeakBytesPerSec = Max(ShowDownload ? _series[0].MaxSample() : 0, ShowUpload ? _series[1].MaxSample() : 0);
        if (redraw) Redraw(); else _renderedFlatZero = false;
    }

    public void Redraw() {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4 || Visibility == Collapsed) return;
        var themeChanged = ThemeKey != _appliedThemeKey;
        if (themeChanged) {
            _appliedThemeKey = ThemeKey; bool hc = IsHighContrast, dark = IsDarkTheme;
            var gridStroke = hc ? DividerBrush() : BrushOf(ColorOf(dark ? 0x2494A3B8u : 0x1C94A3B8u));
            var labelFg = hc ? PrimaryTextBrush() : SubtleTextBrush();
            var dotRing = hc ? PrimaryTextBrush() : BrushOf(ColorOf(dark ? 0xEB202020u : 0xEBFFFFFFu));
            _series[0].ApplyTheme(hc ? AccessibleSuccessColor() : ColorOf(dark ? 0xFF34D399u : 0xFF10B981u), dotRing, dark);
            _series[1].ApplyTheme(hc ? AccessibleAccentColor() : ColorOf(dark ? 0xFF38BDF8u : 0xFF0EA5E9u), dotRing, dark);
            for (var i = 0; i < 3; i++) (_gridLines[i].Stroke, _yLabels[i].Foreground) = (gridStroke, labelFg);
        }
        double dMax = _series[0].MaxSample(), uMax = _series[1].MaxSample();
        PeakBytesPerSec = Max(ShowDownload ? dMax : 0, ShowUpload ? uMax : 0);
        var maxScale = Max(1024, PeakBytesPerSec) * 1.22;
        bool sizeChg = Abs(w - _lastW) > 0.5 || Abs(h - _lastH) > 0.5, scaleChg = Abs(maxScale - _lastMaxScale) > 0.5;
        bool toggleChg = ShowDownload != _lastShowDown || ShowUpload != _lastShowUp;
        if (sizeChg || scaleChg) {
            (_lastW, _lastH, _lastMaxScale) = (w, h, maxScale);
            ReadOnlySpan<double> ratios = [0.10, 0.52, 0.94], vals = [maxScale, maxScale * 0.5, 0];
            for (var i = 0; i < 3; i++) {
                var y = h * ratios[i];
                if (sizeChg) {
                    (_gridLines[i].X1, _gridLines[i].X2, _gridLines[i].Y1, _gridLines[i].Y2) = (0, w, y, y);
                    Canvas.SetLeft(_yLabels[i], 4); Canvas.SetTop(_yLabels[i], Max(0, y - 14));
                }
                SetText(_yLabels[i], I18n.FormatCompactAxisRate(vals[i]));
            }
        }
        var allZero = dMax == 0 && uMax == 0;
        if (_renderedFlatZero && allZero && !sizeChg && !themeChanged && !toggleChg) return;
        (_lastShowDown, _lastShowUp) = (ShowDownload, ShowUpload);
        var dirty = sizeChg || scaleChg || themeChanged || toggleChg;
        _series[0].UpdateGeometry(ShowDownload, dMax, w, h, maxScale, dirty);
        _series[1].UpdateGeometry(ShowUpload, uMax, w, h, maxScale, dirty);
        _renderedFlatZero = allZero;
    }

    private sealed class SeriesVisual {
        private readonly double[] _samples;
        private readonly PointCollection _linePts = new(), _fillPts = new();
        private readonly Point[] _lineCache, _fillCache;
        private readonly LinearGradientBrush _area = new() { StartPoint = new(0, 0), EndPoint = new(0, 1),
            GradientStops = { new GradientStop { Offset = 0 }, new GradientStop { Offset = 1 } } };
        private readonly byte _lightAlpha, _darkAlpha;
        private int _head;
        private bool _wasFlatZero;
        public Polygon Fill { get; }
        public Polyline Line { get; }
        public Ellipse Dot { get; } = new() { Width = 8, Height = 8, StrokeThickness = 1.5, Visibility = Collapsed };

        public SeriesVisual(int cap, byte lightAlpha, byte darkAlpha) {
            (_samples, _lightAlpha, _darkAlpha) = (new double[cap], lightAlpha, darkAlpha);
            (_lineCache, _fillCache) = (new Point[cap], new Point[cap + 2]);
            var unset = new Point(-1e9, -1e9); Array.Fill(_lineCache, unset); Array.Fill(_fillCache, unset);
            for (var i = 0; i < cap + 2; i++) { _fillPts.Add(default); if (i < cap) _linePts.Add(default); }
            Fill = new() { Fill = _area, Points = _fillPts };
            Line = new() { StrokeThickness = 2.2, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Points = _linePts };
        }
        public void Push(double v) { _samples[_head] = v; if (++_head == _samples.Length) _head = 0; }
        public void Reset() { Array.Clear(_samples); _head = 0; _wasFlatZero = false; }
        public double MaxSample() { double m = 0; foreach (var v in _samples) if (v > m) m = v; return m; }
        public void ApplyTheme(Color c, Brush dotRing, bool dark) {
            Line.Stroke = Dot.Fill = BrushOf(c); Dot.Stroke = dotRing;
            _area.GradientStops[0].Color = Color.FromArgb(dark ? _darkAlpha : _lightAlpha, c.R, c.G, c.B);
            _area.GradientStops[1].Color = Color.FromArgb(dark ? (byte)10 : (byte)4, c.R, c.G, c.B);
        }
        private static void SetPt(PointCollection col, Point[] cache, int i, Point pt) {
            if (!(Abs(cache[i].X - pt.X) <= 0.05 && Abs(cache[i].Y - pt.Y) <= 0.05)) col[i] = cache[i] = pt;
        }
        public bool HasNonZeroRenderedPoints(double height) => Line.Points.Count > 1 && Fill.Points.Count > 2
            && Line.Points[^1].X > 20 && Line.Points[^1].Y < height - 8 && Fill.Points[^1].X > 20;
        public void UpdateGeometry(bool visible, double maxVal, double width, double height, double maxScale, bool dirty) {
            SetVis(Line, visible); SetVis(Fill, visible && !IsHighContrast);
            if (!visible) { Dot.Visibility = Collapsed; _wasFlatZero = false; return; }
            if (maxVal == 0 && _wasFlatZero && !dirty) return;
            int cap = _samples.Length, idx = _head;
            double plotW = Max(4, width - 4), stepX = plotW / Max(1, cap - 1), bottomY = height - 4, usableH = height - 12;
            SetPt(_fillPts, _fillCache, 0, new(0, bottomY)); Point lastPt = default;
            for (var i = 0; i < cap; i++) {
                var pt = new Point(i * stepX, bottomY - Clamp(_samples[idx] / maxScale, 0, 1) * usableH);
                if (++idx == cap) idx = 0;
                SetPt(_linePts, _lineCache, i, lastPt = pt); SetPt(_fillPts, _fillCache, i + 1, pt);
            }
            SetPt(_fillPts, _fillCache, cap + 1, new(plotW, bottomY)); _wasFlatZero = maxVal == 0;
            var latest = _samples[_head == 0 ? cap - 1 : _head - 1]; SetVis(Dot, latest > 0);
            if (latest > 0) { Canvas.SetLeft(Dot, lastPt.X - 4); Canvas.SetTop(Dot, lastPt.Y - 4); }
        }
    }
}
