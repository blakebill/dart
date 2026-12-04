using Dart.App.Helpers;
using Dart.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Dart.App.Controls;

public sealed partial class TrafficChartControl : UserControl
{
    private readonly Canvas _canvas = new();
    private readonly SeriesVisual _down;
    private readonly SeriesVisual _up;
    private readonly Line[] _gridLines = [new(), new(), new()];
    private readonly TextBlock[] _yLabels = [new(), new(), new()];
    private int _appliedThemeKey = -1;
    private double _lastLayoutW = -1;
    private double _lastLayoutH = -1;
    private double _lastMaxScale = -1;
    private bool _renderedFlatZero;
    private bool _lastShowDown = true;
    private bool _lastShowUp = true;

    public bool ShowDownload { get; set; } = true;
    public bool ShowUpload { get; set; } = true;
    public double PeakBytesPerSec { get; private set; }
    internal long SuppressScrollbarJitterUntilTick { get; set; }

    public TrafficChartControl(int capacitySeconds = 60)
    {
        _down = new SeriesVisual(capacitySeconds, 72, 96, Color.FromArgb(255, 16, 185, 129));
        _up = new SeriesVisual(capacitySeconds, 64, 86, Color.FromArgb(255, 14, 165, 233));

        // Per windows-apps-develop.pdf p. 6 ("Accessible names for images / charts")
        AutomationProperties.SetName(this, "Real-time network throughput chart");

        for (var i = 0; i < 3; i++)
        {
            _gridLines[i].StrokeThickness = 1;
            if (i < 2) _gridLines[i].StrokeDashArray = [3, 3];
            _canvas.Children.Add(_gridLines[i]);

            _yLabels[i].FontSize = 10;
            _yLabels[i].FontFamily = UiKit.MonoFontFamily;
            AutomationProperties.SetAccessibilityView(_yLabels[i], AccessibilityView.Raw);
            _canvas.Children.Add(_yLabels[i]);
        }

        _canvas.Children.Add(_down.Fill);
        _canvas.Children.Add(_up.Fill);
        _canvas.Children.Add(_down.Line);
        _canvas.Children.Add(_up.Line);
        _canvas.Children.Add(_down.LiveDot);
        _canvas.Children.Add(_up.LiveDot);
        Content = _canvas;

        SizeChanged += (_, e) =>
        {
            if (_lastLayoutW > 0 &&
                Environment.TickCount64 < SuppressScrollbarJitterUntilTick &&
                Math.Abs(e.NewSize.Width - _lastLayoutW) <= 20 &&
                Math.Abs(e.NewSize.Height - _lastLayoutH) <= 1.5)
            {
                return;
            }
            Redraw();
        };
    }

    public void UpdateAccessibleSummary(string summary) => AutomationProperties.SetName(this, summary);

    public void PushSample(long upBytesPerSec, long downBytesPerSec, bool redraw = true)
    {
        var down = Math.Max(0, downBytesPerSec);
        var up = Math.Max(0, upBytesPerSec);
        if (_renderedFlatZero && down == 0 && up == 0) return;

        _down.Push(down);
        _up.Push(up);
        PeakBytesPerSec = Math.Max(ShowDownload ? _down.MaxSample() : 0, ShowUpload ? _up.MaxSample() : 0);
        if (!redraw)
        {
            _renderedFlatZero = false;
            return;
        }
        Redraw();
    }

    public void Reset()
    {
        _down.Reset();
        _up.Reset();
        PeakBytesPerSec = 0;
        _renderedFlatZero = false;
        Redraw();
    }

    public void Redraw()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 4 || h <= 4 || Visibility == Visibility.Collapsed) return;

        var themeKey = (UiKit.IsDarkTheme ? 1 : 0) | (UiKit.IsHighContrast ? 2 : 0);
        var themeChanged = themeKey != _appliedThemeKey;
        if (themeChanged)
        {
            _appliedThemeKey = themeKey;
            var gridStroke = UiKit.IsHighContrast
                ? UiKit.DividerBrush()
                : UiKit.BrushOf(Color.FromArgb(UiKit.IsDarkTheme ? (byte)36 : (byte)28, 148, 163, 184));
            var labelForeground = UiKit.IsHighContrast ? UiKit.PrimaryTextBrush() : UiKit.SubtleTextBrush();
            var dotRing = UiKit.IsHighContrast
                ? UiKit.PrimaryTextBrush()
                : UiKit.BrushOf(UiKit.IsDarkTheme ? Color.FromArgb(235, 32, 32, 32) : Color.FromArgb(235, 255, 255, 255));

            var downColor = UiKit.IsHighContrast
                ? UiKit.AccessibleSuccessColor()
                : (UiKit.IsDarkTheme ? Color.FromArgb(255, 52, 211, 153) : Color.FromArgb(255, 16, 185, 129));
            var upColor = UiKit.IsHighContrast
                ? UiKit.AccessibleAccentColor()
                : (UiKit.IsDarkTheme ? Color.FromArgb(255, 56, 189, 248) : Color.FromArgb(255, 14, 165, 233));

            _down.ApplyTheme(downColor, dotRing, UiKit.IsDarkTheme);
            _up.ApplyTheme(upColor, dotRing, UiKit.IsDarkTheme);

            for (var i = 0; i < 3; i++)
            {
                _gridLines[i].Stroke = gridStroke;
                _yLabels[i].Foreground = labelForeground;
            }
        }

        var actualMax = Math.Max(ShowDownload ? _down.MaxSample() : 0, ShowUpload ? _up.MaxSample() : 0);
        PeakBytesPerSec = actualMax;
        var maxScale = Math.Max(1024, actualMax) * 1.22;

        var sizeChanged = Math.Abs(w - _lastLayoutW) > 0.5 || Math.Abs(h - _lastLayoutH) > 0.5;
        var scaleChanged = Math.Abs(maxScale - _lastMaxScale) > 0.5;
        var seriesToggleChanged = ShowDownload != _lastShowDown || ShowUpload != _lastShowUp;

        if (sizeChanged || scaleChanged)
        {
            _lastLayoutW = w;
            _lastLayoutH = h;
            _lastMaxScale = maxScale;

            ReadOnlySpan<double> ratios = [0.10, 0.52, 0.94];
            ReadOnlySpan<double> values = [maxScale, maxScale * 0.5, 0];
            for (var i = 0; i < 3; i++)
            {
                var y = h * ratios[i];
                if (sizeChanged)
                {
                    _gridLines[i].X1 = 0;
                    _gridLines[i].X2 = w;
                    _gridLines[i].Y1 = _gridLines[i].Y2 = y;
                    Canvas.SetLeft(_yLabels[i], 4);
                    Canvas.SetTop(_yLabels[i], Math.Max(0, y - 14));
                }

                var labelText = I18n.FormatCompactAxisRate(values[i]);
                if (!string.Equals(_yLabels[i].Text, labelText, StringComparison.Ordinal))
                    _yLabels[i].Text = labelText;
            }
        }

        if (_renderedFlatZero && actualMax == 0 && !sizeChanged && !themeChanged && !seriesToggleChanged)
            return;

        _lastShowDown = ShowDownload;
        _lastShowUp = ShowUpload;
        _down.UpdateGeometry(ShowDownload, w, h, maxScale);
        _up.UpdateGeometry(ShowUpload, w, h, maxScale);
        _renderedFlatZero = actualMax == 0;
    }

    private sealed class SeriesVisual
    {
        private readonly double[] _samples;
        private readonly PointCollection _linePts = [];
        private readonly PointCollection _fillPts = [];
        private readonly LinearGradientBrush _areaBrush;
        private readonly byte _lightTopAlpha;
        private readonly byte _darkTopAlpha;

        public Polygon Fill { get; }
        public Polyline Line { get; }
        public Ellipse LiveDot { get; }

        public SeriesVisual(int capacity, byte lightTopAlpha, byte darkTopAlpha, Color initialColor)
        {
            _samples = new double[capacity];
            _lightTopAlpha = lightTopAlpha;
            _darkTopAlpha = darkTopAlpha;

            for (var i = 0; i < capacity; i++) _linePts.Add(default);
            for (var i = 0; i < capacity + 2; i++) _fillPts.Add(default);

            _areaBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(lightTopAlpha, initialColor.R, initialColor.G, initialColor.B), Offset = 0.0 },
                    new GradientStop { Color = Color.FromArgb(4, initialColor.R, initialColor.G, initialColor.B), Offset = 1.0 }
                }
            };

            Fill = new Polygon { Fill = _areaBrush, Points = _fillPts };
            Line = new Polyline
            {
                StrokeThickness = 2.2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Points = _linePts
            };
            LiveDot = new Ellipse { Width = 8, Height = 8, StrokeThickness = 1.5, Visibility = Visibility.Collapsed };
        }

        public void Push(double value)
        {
            Array.Copy(_samples, 1, _samples, 0, _samples.Length - 1);
            _samples[^1] = value;
        }

        public void Reset() => Array.Clear(_samples);

        public double MaxSample()
        {
            double max = 0;
            for (var i = 0; i < _samples.Length; i++)
                if (_samples[i] > max) max = _samples[i];
            return max;
        }

        public void ApplyTheme(Color color, Brush dotRing, bool isDark)
        {
            var stroke = UiKit.BrushOf(color);
            Line.Stroke = LiveDot.Fill = stroke;
            LiveDot.Stroke = dotRing;
            _areaBrush.GradientStops[0].Color = Color.FromArgb(isDark ? _darkTopAlpha : _lightTopAlpha, color.R, color.G, color.B);
            _areaBrush.GradientStops[1].Color = Color.FromArgb(isDark ? (byte)10 : (byte)4, color.R, color.G, color.B);
        }

        public void UpdateGeometry(bool visible, double width, double height, double maxScale)
        {
            Line.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            Fill.Visibility = visible && !UiKit.IsHighContrast ? Visibility.Visible : Visibility.Collapsed;
            if (!visible)
            {
                LiveDot.Visibility = Visibility.Collapsed;
                return;
            }

            var cap = _samples.Length;
            var plotWidth = Math.Max(4, width - 4);
            var stepX = plotWidth / Math.Max(1, cap - 1);
            var bottomY = height - 4;

            _fillPts[0] = new Point(0, bottomY);
            Point lastPt = default;
            for (var i = 0; i < cap; i++)
            {
                var pt = new Point(i * stepX, bottomY - Math.Clamp(_samples[i] / maxScale, 0, 1) * (height - 12));
                _linePts[i] = lastPt = pt;
                _fillPts[i + 1] = pt;
            }
            _fillPts[cap + 1] = new Point(plotWidth, bottomY);

            if (_samples[^1] > 0)
            {
                LiveDot.Visibility = Visibility.Visible;
                Canvas.SetLeft(LiveDot, lastPt.X - 4);
                Canvas.SetTop(LiveDot, lastPt.Y - 4);
            }
            else
            {
                LiveDot.Visibility = Visibility.Collapsed;
            }
        }
    }
}
