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
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Controls;

public sealed partial class TrafficChartControl : UserControl {
    private const int GridStepSamples = 4;
    private readonly int _capacity;
    private readonly Grid _plotHost = new() { BorderThickness = new(1), CornerRadius = new(2), UseLayoutRounding = true };
    private readonly Canvas _plotCanvas = new();
    private readonly RectangleGeometry _plotClip = new();
    private readonly SeriesVisual[] _series;
    private readonly Line[] _vGridLines, _hGridLines = new Line[7];
    private readonly Line _peakGuideLine = new() { StrokeThickness = 1, Visibility = Collapsed };
    private readonly TextBlock _titleLabel = Txt("吞吐量", 10.5, subtle: true),
        _ceilingLabel = new() { Text = "10 KB/s", FontSize = 10.5, FontFamily = MonoFontFamily, HorizontalAlignment = HAlign.Right },
        _leftTimeLabel = Txt(size: 10.5, subtle: true),
        _rightTimeLabel = new() { Text = "0", FontSize = 10.5, FontFamily = MonoFontFamily, HorizontalAlignment = HAlign.Right },
        _peakGuideLabel = new() {
            FontSize = 10, FontFamily = MonoFontFamily, HorizontalAlignment = HAlign.Right,
            VerticalAlignment = VAlign.Top, IsHitTestVisible = false, Visibility = Collapsed
        };
    private Color _downColor, _upColor;
    private int _appliedThemeKey = -1;
    private uint _tickCount, _lastGridTick = uint.MaxValue;
    private double _lastW = -1e9, _lastH = -1e9, _lastMaxScale = -1e9, _lastPeakLabelTop = -1e9;
    private bool _renderedFlatZero, _lastShowDown = true, _lastShowUp = true, _isEn, _hasPeakStyle, _lastPeakIsUp;

    public bool ShowDownload { get; set; } = true;
    public bool ShowUpload { get; set; } = true;
    public double PeakBytesPerSec { get; private set; }
    internal long SuppressScrollbarJitterUntilTick { get; set; }
    internal bool HasRenderedNonZeroCurveForTest {
        get {
            var (pw, ph) = ResolvePlotSize();
            return pw > 20 && ph > 20
                && _vGridLines.Length > 0 && _vGridLines[0].Visibility == Visible
                && _hGridLines[0].Visibility == Visible
                && _series[0].HasNonZeroRenderedPoints(ph)
                && _series[1].HasNonZeroRenderedPoints(ph);
        }
    }

    public TrafficChartControl(int capacitySeconds = 60) {
        _capacity = Max(8, capacitySeconds);
        _series = [new(_capacity, 46, 58, 10, 16, 1.65, dashed: false), new(_capacity, 38, 50, 8, 12, 1.5, dashed: true)];
        _vGridLines = new Line[Max(1, (_capacity + GridStepSamples - 1) / GridStepSamples)];
        SetName(this, "Real-time network throughput chart");
        _leftTimeLabel.Text = $"{_capacity} 秒";
        foreach (var tb in new[] { _titleLabel, _ceilingLabel, _leftTimeLabel, _rightTimeLabel, _peakGuideLabel })
            AutomationProperties.SetAccessibilityView(tb, AccessibilityView.Raw);

        _plotCanvas.Clip = _plotClip;
        for (var i = 0; i < _vGridLines.Length; i++) {
            _vGridLines[i] = new() { StrokeThickness = 1, Visibility = Collapsed };
            _plotCanvas.Children.Add(_vGridLines[i]);
        }
        for (var i = 0; i < _hGridLines.Length; i++) {
            _hGridLines[i] = new() { StrokeThickness = 1, Visibility = Collapsed };
            _plotCanvas.Children.Add(_hGridLines[i]);
        }
        AddTo(_plotCanvas, _series[0].Fill, _series[1].Fill, _peakGuideLine, _series[0].Line, _series[1].Line);
        AddTo(_plotHost, _plotCanvas, _peakGuideLabel);

        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = Star() });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var topRow = Cols("1*,Auto", 8, _titleLabel, _ceilingLabel); topRow.Margin = new(0, 0, 0, 3);
        var botRow = Cols("1*,Auto", 8, _leftTimeLabel, _rightTimeLabel); botRow.Margin = new(0, 3, 0, 0);
        Grid.SetRow(topRow, 0); Grid.SetRow(_plotHost, 1); Grid.SetRow(botRow, 2);
        Content = AddTo(root, topRow, _plotHost, botRow);

        SizeChanged += (_, e) => OnControlSized(e.NewSize.Width, e.NewSize.Height);
        _plotHost.SizeChanged += (_, e) => OnControlSized(e.NewSize.Width, e.NewSize.Height);
    }

    private void OnControlSized(double newW, double newH) {
        if (_lastW < 0 || Environment.TickCount64 >= SuppressScrollbarJitterUntilTick
            || !(Abs(newW - _lastW) <= 20) || !(Abs(newH - _lastH) <= 1.5))
            Redraw();
    }

    private (double Width, double Height) ResolvePlotSize() => (
        _plotHost.ActualWidth > 4 ? _plotHost.ActualWidth - 2 : Max(0, ActualWidth - 2),
        _plotHost.ActualHeight > 4 ? _plotHost.ActualHeight - 2 : Max(0, ActualHeight - 36));

    public void SetLanguage(string? lang) {
        var en = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        if (en == _isEn && _titleLabel.Text.Length > 0) return;
        _isEn = en;
        SetText(_titleLabel, en ? "Throughput" : "吞吐量");
        SetText(_leftTimeLabel, en ? $"{_capacity} seconds" : $"{_capacity} 秒");
    }

    public void UpdateAccessibleSummary(string summary) => SetName(this, summary);

    public void Reset() {
        foreach (var s in _series) s.Reset();
        PeakBytesPerSec = 0; _tickCount = 0; _lastGridTick = uint.MaxValue;
        _renderedFlatZero = false; _lastPeakLabelTop = -1e9;
        Redraw();
    }

    public void PushSample(long upBytesPerSec, long downBytesPerSec, bool redraw = true) {
        long down = Max(0, downBytesPerSec), up = Max(0, upBytesPerSec);
        if (_renderedFlatZero && down == 0 && up == 0) return;
        _tickCount++;
        _series[0].Push(down); _series[1].Push(up);
        PeakBytesPerSec = Max(ShowDownload ? _series[0].MaxSample() : 0, ShowUpload ? _series[1].MaxSample() : 0);
        if (redraw) Redraw(); else _renderedFlatZero = false;
    }

    public void Redraw() {
        if (Visibility == Collapsed) return;
        var (w, h) = ResolvePlotSize();
        if (w <= 4 || h <= 4) return;

        var themeChanged = ThemeKey != _appliedThemeKey;
        if (themeChanged) {
            _appliedThemeKey = ThemeKey; _hasPeakStyle = false;
            bool hc = IsHighContrast, dark = IsDarkTheme;
            var gridStroke = hc ? DividerBrush() : BrushOf(ColorOf(dark ? 0x2094A3B8u : 0x2064748Bu));
            var labelFg = hc ? PrimaryTextBrush() : SubtleTextBrush();
            _plotHost.Background = hc ? TransparentBrush : BrushOf(ColorOf(dark ? 0x360B1120u : 0xFFFFFFFFu));
            _plotHost.BorderBrush = hc ? DividerBrush() : BrushOf(ColorOf(dark ? 0x4694A3B8u : 0x4664748Bu));
            _downColor = hc ? AccessibleSuccessColor() : ColorOf(dark ? 0xFF34D399u : 0xFF10B981u);
            _upColor = hc ? AccessibleAccentColor() : ColorOf(dark ? 0xFF38BDF8u : 0xFF0EA5E9u);
            _series[0].ApplyTheme(_downColor, dark);
            _series[1].ApplyTheme(_upColor, dark);
            foreach (var l in _vGridLines) l.Stroke = gridStroke;
            foreach (var l in _hGridLines) l.Stroke = gridStroke;
            _titleLabel.Foreground = _ceilingLabel.Foreground = _leftTimeLabel.Foreground = _rightTimeLabel.Foreground = labelFg;
        }

        double dMax = _series[0].MaxSample(), uMax = _series[1].MaxSample();
        double visDownMax = ShowDownload ? dMax : 0, visUpMax = ShowUpload ? uMax : 0;
        PeakBytesPerSec = Max(visDownMax, visUpMax);
        var maxScale = I18n.ComputeNiceGraphCeiling(PeakBytesPerSec);

        bool sizeChg = !(Abs(w - _lastW) <= 0.5) || !(Abs(h - _lastH) <= 0.5);
        bool scaleChg = !(Abs(maxScale - _lastMaxScale) <= 0.5);
        bool toggleChg = ShowDownload != _lastShowDown || ShowUpload != _lastShowUp;
        bool gridTickChg = _tickCount != _lastGridTick;

        if (sizeChg) {
            (_lastW, _lastH) = (w, h);
            _plotClip.Rect = new(0, 0, w, h);
            var rows = h >= 200 ? 8 : h >= 140 ? 6 : 4;
            for (var i = 0; i < _hGridLines.Length; i++) {
                var show = i < rows - 1;
                SetVis(_hGridLines[i], show);
                if (!show) continue;
                var y = Round(h * (i + 1) / rows);
                (_hGridLines[i].X1, _hGridLines[i].X2, _hGridLines[i].Y1, _hGridLines[i].Y2) = (0, w, y, y);
            }
        }
        if (sizeChg || gridTickChg) {
            _lastGridTick = _tickCount;
            var stepX = w / Max(1, _capacity - 1);
            var used = 0;
            for (var i = 1; i < _capacity - 1 && used < _vGridLines.Length; i++) {
                if ((_tickCount + (uint)i) % GridStepSamples != 0) continue;
                var x = Round(i * stepX);
                var line = _vGridLines[used++];
                (line.X1, line.X2, line.Y1, line.Y2) = (x, x, 0, h);
                SetVis(line, true);
            }
            for (var i = used; i < _vGridLines.Length; i++) SetVis(_vGridLines[i], false);
        }
        if (scaleChg || sizeChg) {
            _lastMaxScale = maxScale;
            SetText(_ceilingLabel, I18n.FormatGraphScaleRate(maxScale));
        }

        var showPeak = PeakBytesPerSec >= 1024 && h >= 52;
        SetVis(_peakGuideLine, showPeak);
        SetVis(_peakGuideLabel, showPeak);
        if (showPeak) {
            var peakIsUp = visUpMax > visDownMax;
            if (!_hasPeakStyle || peakIsUp != _lastPeakIsUp || themeChanged) {
                (_hasPeakStyle, _lastPeakIsUp) = (true, peakIsUp);
                var c = peakIsUp ? _upColor : _downColor;
                _peakGuideLine.Stroke = IsHighContrast ? PrimaryTextBrush() : BrushOf(Color.FromArgb(0x8C, c.R, c.G, c.B));
                _peakGuideLabel.Foreground = IsHighContrast ? PrimaryTextBrush() : BrushOf(Color.FromArgb(0xDC, c.R, c.G, c.B));
            }
            var peakY = Round(Clamp(h - Clamp(PeakBytesPerSec / maxScale, 0, 1) * h, 1, h - 1));
            (_peakGuideLine.X1, _peakGuideLine.X2, _peakGuideLine.Y1, _peakGuideLine.Y2) = (0, w, peakY, peakY);
            SetText(_peakGuideLabel, I18n.FormatGraphScaleRate(PeakBytesPerSec));
            var lblTop = peakY >= 15 ? peakY - 14 : peakY + 2;
            if (!(Abs(lblTop - _lastPeakLabelTop) <= 0.5)) {
                _lastPeakLabelTop = lblTop;
                _peakGuideLabel.Margin = new(0, lblTop, 5, 0);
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
        private readonly LinearGradientBrush _area = new() {
            StartPoint = new(0, 0), EndPoint = new(0, 1),
            GradientStops = { new GradientStop { Offset = 0 }, new GradientStop { Offset = 1 } }
        };
        private readonly byte _lightTopA, _darkTopA, _lightBotA, _darkBotA;
        private int _head;
        private bool _wasFlatZero;
        public Polygon Fill { get; }
        public Polyline Line { get; }

        public SeriesVisual(int cap, byte lightTopA, byte darkTopA, byte lightBotA, byte darkBotA, double thickness, bool dashed) {
            (_samples, _lightTopA, _darkTopA, _lightBotA, _darkBotA) = (new double[cap], lightTopA, darkTopA, lightBotA, darkBotA);
            (_lineCache, _fillCache) = (new Point[cap], new Point[cap + 2]);
            var unset = new Point(-1e9, -1e9);
            Array.Fill(_lineCache, unset); Array.Fill(_fillCache, unset);
            for (var i = 0; i < cap + 2; i++) { _fillPts.Add(default); if (i < cap) _linePts.Add(default); }
            Fill = new() { Fill = _area, Points = _fillPts };
            Line = new() {
                StrokeThickness = thickness, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Points = _linePts
            };
            if (dashed) Line.StrokeDashArray = new() { 3, 2 };
        }

        public void Push(double v) { _samples[_head] = v; if (++_head == _samples.Length) _head = 0; }
        public void Reset() { Array.Clear(_samples); _head = 0; _wasFlatZero = false; }
        public double MaxSample() { double m = 0; foreach (var v in _samples) if (v > m) m = v; return m; }

        public void ApplyTheme(Color c, bool dark) {
            Line.Stroke = BrushOf(c);
            _area.GradientStops[0].Color = Color.FromArgb(dark ? _darkTopA : _lightTopA, c.R, c.G, c.B);
            _area.GradientStops[1].Color = Color.FromArgb(dark ? _darkBotA : _lightBotA, c.R, c.G, c.B);
        }

        private static void SetPt(PointCollection col, Point[] cache, int i, Point pt) {
            if (!(Abs(cache[i].X - pt.X) <= 0.05 && Abs(cache[i].Y - pt.Y) <= 0.05)) col[i] = cache[i] = pt;
        }

        public bool HasNonZeroRenderedPoints(double plotH) => Line.Points.Count > 1 && Fill.Points.Count > 2
            && Line.Points[^1].X > 20 && Line.Points[^1].Y < plotH - 3 && Fill.Points[^1].X > 20;

        public void UpdateGeometry(bool visible, double maxVal, double width, double height, double maxScale, bool dirty) {
            SetVis(Line, visible); SetVis(Fill, visible && !IsHighContrast);
            if (!visible) { _wasFlatZero = false; return; }
            if (maxVal == 0 && _wasFlatZero && !dirty) return;
            int cap = _samples.Length, idx = _head;
            double stepX = width / Max(1, cap - 1), usableH = Max(1, height - 1);
            SetPt(_fillPts, _fillCache, 0, new(0, height));
            for (var i = 0; i < cap; i++) {
                var pt = new Point(i * stepX, height - Clamp(_samples[idx] / maxScale, 0, 1) * usableH);
                if (++idx == cap) idx = 0;
                SetPt(_linePts, _lineCache, i, pt); SetPt(_fillPts, _fillCache, i + 1, pt);
            }
            SetPt(_fillPts, _fillCache, cap + 1, new(width, height));
            _wasFlatZero = maxVal == 0;
        }
    }
}
