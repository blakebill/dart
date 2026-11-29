using Dart.App.Helpers;
using Dart.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Dart.App.Controls;

public sealed partial class TrafficChartControl : UserControl
{
    private readonly int _capacity;
    private readonly double[] _downSamples;
    private readonly double[] _upSamples;

    private readonly Canvas _canvas = new();
    private readonly Polygon _downFill = new();
    private readonly Polygon _upFill = new();
    private readonly Polyline _downLine = new();
    private readonly Polyline _upLine = new();
    private readonly Ellipse _downLiveDot = new() { Width = 8, Height = 8, Visibility = Visibility.Collapsed };
    private readonly Ellipse _upLiveDot = new() { Width = 8, Height = 8, Visibility = Visibility.Collapsed };
    private readonly PointCollection _downLinePts = [];
    private readonly PointCollection _upLinePts = [];
    private readonly PointCollection _downFillPts = [];
    private readonly PointCollection _upFillPts = [];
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

    public TrafficChartControl(int capacitySeconds = 60)
    {
        _capacity = capacitySeconds;
        _downSamples = new double[capacitySeconds];
        _upSamples = new double[capacitySeconds];

        // Per windows-apps-develop.pdf p. 6 ("Accessible names for images / charts")
        AutomationProperties.SetName(this, "Real-time network throughput chart");

        var downColor = Color.FromArgb(255, 16, 185, 129);
        var upColor = Color.FromArgb(255, 14, 165, 233);

        _downFill.Fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(72, 16, 185, 129), Offset = 0.0 },
                new GradientStop { Color = Color.FromArgb(4, 16, 185, 129), Offset = 1.0 }
            }
        };
        _upFill.Fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(64, 14, 165, 233), Offset = 0.0 },
                new GradientStop { Color = Color.FromArgb(4, 14, 165, 233), Offset = 1.0 }
            }
        };

        _downLine.Stroke = new SolidColorBrush(downColor);
        _downLine.StrokeThickness = 2.2;
        _downLine.StrokeLineJoin = PenLineJoin.Round;
        _downLine.StrokeStartLineCap = PenLineCap.Round;
        _downLine.StrokeEndLineCap = PenLineCap.Round;
        _downLine.Points = _downLinePts;

        _upLine.Stroke = new SolidColorBrush(upColor);
        _upLine.StrokeThickness = 2.2;
        _upLine.StrokeLineJoin = PenLineJoin.Round;
        _upLine.StrokeStartLineCap = PenLineCap.Round;
        _upLine.StrokeEndLineCap = PenLineCap.Round;
        _upLine.Points = _upLinePts;

        _downLiveDot.Fill = new SolidColorBrush(downColor);
        _downLiveDot.Stroke = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
        _downLiveDot.StrokeThickness = 1.5;

        _upLiveDot.Fill = new SolidColorBrush(upColor);
        _upLiveDot.Stroke = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255));
        _upLiveDot.StrokeThickness = 1.5;

        _downFill.Points = _downFillPts;
        _upFill.Points = _upFillPts;

        for (var i = 0; i < 3; i++)
        {
            _gridLines[i].StrokeThickness = 1;
            if (i < 2)
                _gridLines[i].StrokeDashArray = [3, 3];
            _canvas.Children.Add(_gridLines[i]);

            _yLabels[i].FontSize = 10;
            _yLabels[i].FontFamily = UiKit.MonoFontFamily;
            AutomationProperties.SetAccessibilityView(_yLabels[i], Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            _canvas.Children.Add(_yLabels[i]);
        }

        _canvas.Children.Add(_downFill);
        _canvas.Children.Add(_upFill);
        _canvas.Children.Add(_downLine);
        _canvas.Children.Add(_upLine);
        _canvas.Children.Add(_downLiveDot);
        _canvas.Children.Add(_upLiveDot);
        Content = _canvas;

        SizeChanged += (_, _) => Redraw();
    }

    public void UpdateAccessibleSummary(string summary)
    {
        AutomationProperties.SetName(this, summary);
    }

    public void PushSample(long upBytesPerSec, long downBytesPerSec)
    {
        var down = Math.Max(0, downBytesPerSec);
        var up = Math.Max(0, upBytesPerSec);
        if (_renderedFlatZero && down == 0 && up == 0)
            return;

        Array.Copy(_downSamples, 1, _downSamples, 0, _capacity - 1);
        Array.Copy(_upSamples, 1, _upSamples, 0, _capacity - 1);
        _downSamples[^1] = down;
        _upSamples[^1] = up;
        Redraw();
    }

    public void Reset()
    {
        Array.Clear(_downSamples);
        Array.Clear(_upSamples);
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
            // Adapt strokes & labels for Light, Dark, and High Contrast (PDF pp. 51-57) using cached brushes
            var gridStroke = UiKit.IsHighContrast
                ? UiKit.DividerBrush()
                : UiKit.BrushOf(Color.FromArgb(UiKit.IsDarkTheme ? (byte)36 : (byte)28, 148, 163, 184));
            var labelForeground = UiKit.IsHighContrast
                ? UiKit.PrimaryTextBrush()
                : UiKit.SubtleTextBrush();

            var downColor = UiKit.IsHighContrast
                ? UiKit.AccessibleSuccessColor()
                : (UiKit.IsDarkTheme ? Color.FromArgb(255, 52, 211, 153) : Color.FromArgb(255, 16, 185, 129));
            var upColor = UiKit.IsHighContrast
                ? UiKit.AccessibleAccentColor()
                : (UiKit.IsDarkTheme ? Color.FromArgb(255, 56, 189, 248) : Color.FromArgb(255, 14, 165, 233));

            var downStroke = UiKit.BrushOf(downColor);
            var upStroke = UiKit.BrushOf(upColor);
            var dotRing = UiKit.IsHighContrast
                ? UiKit.PrimaryTextBrush()
                : UiKit.BrushOf(UiKit.IsDarkTheme ? Color.FromArgb(235, 32, 32, 32) : Color.FromArgb(235, 255, 255, 255));

            _downLine.Stroke = downStroke;
            _upLine.Stroke = upStroke;
            _downLiveDot.Fill = downStroke;
            _upLiveDot.Fill = upStroke;
            _downLiveDot.Stroke = dotRing;
            _upLiveDot.Stroke = dotRing;

            if (_downFill.Fill is LinearGradientBrush df && df.GradientStops.Count >= 2)
            {
                df.GradientStops[0].Color = Color.FromArgb(UiKit.IsDarkTheme ? (byte)96 : (byte)72, downColor.R, downColor.G, downColor.B);
                df.GradientStops[1].Color = Color.FromArgb(UiKit.IsDarkTheme ? (byte)10 : (byte)4, downColor.R, downColor.G, downColor.B);
            }
            if (_upFill.Fill is LinearGradientBrush uf && uf.GradientStops.Count >= 2)
            {
                uf.GradientStops[0].Color = Color.FromArgb(UiKit.IsDarkTheme ? (byte)86 : (byte)64, upColor.R, upColor.G, upColor.B);
                uf.GradientStops[1].Color = Color.FromArgb(UiKit.IsDarkTheme ? (byte)10 : (byte)4, upColor.R, upColor.G, upColor.B);
            }

            for (var i = 0; i < 3; i++)
            {
                _gridLines[i].Stroke = gridStroke;
                _yLabels[i].Foreground = labelForeground;
            }
        }

        double peak = 1024;
        double actualMax = 0;
        for (var i = 0; i < _capacity; i++)
        {
            if (ShowDownload && _downSamples[i] > actualMax) actualMax = _downSamples[i];
            if (ShowUpload && _upSamples[i] > actualMax) actualMax = _upSamples[i];
        }
        PeakBytesPerSec = actualMax;
        if (actualMax > peak) peak = actualMax;
        var maxScale = peak * 1.22;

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
                    _gridLines[i].Y1 = y;
                    _gridLines[i].Y2 = y;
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
        UpdateSeriesGeometry(_downSamples, ShowDownload, w, h, maxScale, _downLine, _downFill, _downLiveDot, _downLinePts, _downFillPts);
        UpdateSeriesGeometry(_upSamples, ShowUpload, w, h, maxScale, _upLine, _upFill, _upLiveDot, _upLinePts, _upFillPts);
        _renderedFlatZero = actualMax == 0;
    }

    private void UpdateSeriesGeometry(
        double[] samples,
        bool visible,
        double width,
        double height,
        double maxScale,
        Polyline line,
        Polygon fill,
        Ellipse liveDot,
        PointCollection linePts,
        PointCollection fillPts)
    {
        line.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        fill.Visibility = visible && !UiKit.IsHighContrast ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            liveDot.Visibility = Visibility.Collapsed;
            return;
        }

        var plotWidth = Math.Max(4, width - 4);
        var stepX = plotWidth / Math.Max(1, _capacity - 1);
        var bottomY = height - 4;

        if (linePts.Count != _capacity)
        {
            linePts.Clear();
            for (var i = 0; i < _capacity; i++)
                linePts.Add(default);
        }

        if (fillPts.Count != _capacity + 2)
        {
            fillPts.Clear();
            for (var i = 0; i < _capacity + 2; i++)
                fillPts.Add(default);
        }

        fillPts[0] = new Point(0, bottomY);

        Point lastPt = default;
        for (var i = 0; i < _capacity; i++)
        {
            var x = i * stepX;
            var norm = Math.Clamp(samples[i] / maxScale, 0, 1);
            var y = bottomY - norm * (height - 12);
            var pt = new Point(x, y);
            linePts[i] = pt;
            lastPt = pt;
            fillPts[i + 1] = pt;
        }

        fillPts[_capacity + 1] = new Point(plotWidth, bottomY);
        if (samples[^1] > 0)
        {
            liveDot.Visibility = Visibility.Visible;
            Canvas.SetLeft(liveDot, lastPt.X - 4);
            Canvas.SetTop(liveDot, lastPt.Y - 4);
        }
        else
        {
            liveDot.Visibility = Visibility.Collapsed;
        }
    }
}
