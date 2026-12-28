using System.Collections.Concurrent;
using System.Text;
using Dart.Core.Parsers;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Dart.App.Services.VelopackLifecycle;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using SubSvc = Dart.Core.Parsers.SubscriptionService;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;
using VK = Windows.System.VirtualKey;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.App.Dialogs;

internal sealed partial class RawProfileEditorWindow : Window {
    private const int MaxPoolRows = 80, HChunkStride = 160, MaxUndoDepth = 64, LiveValidationDebounceMs = 300,
        MaxHighlightedLineLength = 1024, MaxInlineRunsPerRow = 16;
    private const double RowHeight = 20.0, TextPadX = 8.0;
    private static readonly FontFamily EditorFont = new("Consolas, Microsoft YaHei UI");
    private static readonly ConcurrentDictionary<nint, RawProfileEditorWindow> ActiveWindows = new();

    private readonly record struct UndoPatch(int At, int NewCount, string[] OldLines, (int Line, int Char) Cursor, int MaxCols);

    private sealed class RowSlot(TextBlock g, Border s, TextBlock c) {
        public readonly TextBlock Gutter = g, Code = c;
        public readonly Border Sel = s;
        private readonly List<Run> _runPool = new(8);
        public string? LineRef;
        public int AnchorCol = -1, Start, End;
        public string Text = "";
        public void SetSlice(
            string? r, int a, int st, int en, string t,
            List<YamlTokenSpan> tokens, SolidColorBrush[] tokenBrushes) {
            var changed = !string.Equals(Text, t, StringComparison.Ordinal)
                || !ReferenceEquals(LineRef, r) || Start != st || End != en;
            (LineRef, AnchorCol, Start, End, Text) = (r, a, st, en, t);
            if (!changed) return;
            var inlines = Code.Inlines;
            if (t.Length == 0) {
                if (inlines.Count > 0) inlines.Clear();
                return;
            }
            var count = tokens.Count;
            if (count == 0) {
                if (inlines.Count > 0) inlines.Clear();
                return;
            }
            while (_runPool.Count < count) _runPool.Add(new Run());
            var tSpan = t.AsSpan();
            for (var i = 0; i < count; i++) {
                var tok = tokens[i];
                var run = _runPool[i];
                var segSpan = tSpan.Slice(tok.Start, tok.Length);
                if (!run.Text.AsSpan().SequenceEqual(segSpan))
                    run.Text = tok.Start == 0 && tok.Length == t.Length ? t : t.Substring(tok.Start, tok.Length);
                var brush = tokenBrushes[(int)tok.Kind];
                if (!ReferenceEquals(run.Foreground, brush)) run.Foreground = brush;
            }
            while (inlines.Count > count) inlines.RemoveAt(inlines.Count - 1);
            for (var i = inlines.Count; i < count; i++) inlines.Add(_runPool[i]);
        }
    }
    private sealed partial class CodeSurfaceGrid : Grid { public CodeSurfaceGrid() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam); }

    private readonly nint _ownerHwnd;
    private readonly bool _isEn, _allowNonYamlSubscription;
    private readonly Func<string, Task<YamlDiagnostic?>> _onSaveAsync;
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Grid _rootGrid;
    private readonly TitleBar _titleBar;
    private readonly Button _saveBtn, _jumpToErrorBtn, _formatBtn;
    private readonly TextBox _searchBox, _imeProxy;
    private readonly TextBlock _statusMeta, _measureTb;
    private readonly Canvas _gutterCanvas = new() { Width = 54, IsHitTestVisible = false }, _codeCanvas;
    private readonly SolidColorBrush _editorBg = new(), _gutterBg = new(), _selBrush = new(), _fgBrush = new(), _subtleBrush = new();
    private readonly SolidColorBrush _tokKeyBrush = new(), _tokStrBrush = new(), _tokNumBrush = new(), _tokBoolBrush = new(),
        _tokNullBrush = new(), _tokCommentBrush = new(), _tokDashBrush = new(), _tokPunctBrush = new(), _tokAnchorBrush = new();
    private readonly SolidColorBrush _errLineBgBrush = new(), _errBorderBrush = new(), _errDotBrush = new(), _errTextBrush = new();
    private readonly SolidColorBrush[] _tokenBrushes;
    private readonly Border _caretBar, _pointerOverlay, _gutterErrBg, _gutterErrDot, _errLineHighlight;
    private readonly ScrollBar _vBar, _hBar;
    private readonly RectangleGeometry _gutterClip = new() { Rect = new(0, 0, 56, 480) }, _codeClip = new() { Rect = new(0, 0, 780, 480) };
    private readonly TranslateTransform _codeTranslate = new();
    private readonly InfoBar _errorBar = new() { Severity = InfoBarSeverity.Error, Visibility = Collapsed };
    private readonly List<RowSlot> _slots = new(32);
    private readonly List<YamlTokenSpan> _tokenScratch = new(32);
    private readonly List<int> _clusterBounds = new(192);
    private readonly List<UndoPatch> _undo = new(MaxUndoDepth), _redo = new(MaxUndoDepth);
    private readonly List<string> _lines;

    private nint _hwnd;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _caretTimer;
    private CancellationTokenSource? _validationCts, _formatCts;
    private YamlDiagnostic? _activeDiag;
    private bool _ownerDisabled, _closing, _saving, _suppressBars, _suppressProxyText;
    private bool _imeComposing, _editorFocused, _windowActive = true, _caretBlinkOn = true, _dragging, _hadSelection, _xamlRootSub;
    private int _topLine, _leftCol, _maxCols, _docVersion = 1, _visRows = 24, _visCols = 96, _sliceCols = 300, _renderedErrRow = -1;
    private double _codeHostW = 780, _codeHostH = 480, _charPx = 6.87, _cachedCaretStripX = -1000, _lastMeasuredWidth;
    private double _wheelAccV, _wheelAccH, _lastRasterScale = -1;
    private (int Top, int Anchor, int DocVer, int SliceCols) _rendered = (-1, -1, -1, -1);
    private (int Max, int Pos, int Page) _vState = (-1, -1, -1), _hState = (-1, -1, -1);
    private (int Line, int Char) _anchor, _cursor, _renderedSelA = (-1, -1), _renderedSelB = (-1, -1);
    private (int Line, int Char, int Anchor, int SliceCols, int DocVer) _caretCache = (-1, -1, -1, -1, -1);
    private (double X, double Y) _lastCaretPos = (-1e9, -1e9), _lastImePos = (-1e9, -1e9);
    private string _lastMeasuredText = "", _lastQuery = "";

    public FrameworkElement EditorRoot => _rootGrid;
    public static bool HasActiveWindow => !ActiveWindows.IsEmpty;
    private bool HasSelection => _anchor != _cursor;
    private string T(string en, string zh) => _isEn ? en : zh;
    private static int AnchorColOf(int col) => col <= 0 ? 0 : (col / HChunkStride) * HChunkStride;
    private static bool IsKeyDown(VK k) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    private static void DispatchUi(RawProfileEditorWindow w, Action act) { if (w.DispatcherQueue.HasThreadAccess) act(); else w.DispatcherQueue.TryEnqueue(() => act()); }
    private static void ForEachActive(Action<RawProfileEditorWindow> act) { foreach (var w in ActiveWindows.Values) DispatchUi(w, () => act(w)); }
    public static void DismissActive() => ForEachActive(w => w.BeginClose(false, force: true));
    internal static void SyncActiveThemes(bool isDark) => ForEachActive(w => w.ApplyEditorTheme(isDark));
    public static bool TryActivateActive() {
        if (ActiveWindows.Values.FirstOrDefault(w => !w._closing) is not { } w) return false;
        DispatchUi(w, () => {
            if (w._closing) return;
            if (w._hwnd != 0) { W32.ShowWindow(w._hwnd, W32.SW_SHOW); W32.SetForegroundWindow(w._hwnd); }
            TryIgnore(w.Activate);
        });
        return true;
    }
    public static Task<bool> ShowModalAsync(
        nint ownerHwnd, string title, string initialRaw, bool isDark, bool isEn,
        Func<string, Task<string?>> onSaveAsync, Action<RawProfileEditorWindow>? onCreatedForTest = null,
        string? saveButtonText = null, string? footerHint = null, bool allowNonYamlSubscription = false) =>
        ShowModalAsync(ownerHwnd, title, initialRaw, isDark, isEn, async raw => {
            var err = await onSaveAsync(raw);
            return string.IsNullOrEmpty(err) ? null : new YamlDiagnostic(0, 0, err);
        }, onCreatedForTest, saveButtonText, footerHint, allowNonYamlSubscription);

    public static Task<bool> ShowModalAsync(
        nint ownerHwnd, string title, string initialRaw, bool isDark, bool isEn,
        Func<string, Task<YamlDiagnostic?>> onSaveAsync, Action<RawProfileEditorWindow>? onCreatedForTest = null,
        string? saveButtonText = null, string? footerHint = null, bool allowNonYamlSubscription = false) {
        var win = new RawProfileEditorWindow(ownerHwnd, title, initialRaw, isDark, isEn, onSaveAsync,
            saveButtonText, footerHint, allowNonYamlSubscription);
        if (win._hwnd != 0) ActiveWindows[win._hwnd] = win;
        if (ownerHwnd != 0) { W32.EnableWindow(ownerHwnd, false); win._ownerDisabled = true; }
        try { win.Activate(); } catch { win.BeginClose(false, force: true); throw; }
        onCreatedForTest?.Invoke(win); return win._tcs.Task;
    }

    private RawProfileEditorWindow(
        nint ownerHwnd, string title, string initialRaw, bool isDark, bool isEn, Func<string, Task<YamlDiagnostic?>> onSaveAsync,
        string? saveButtonText = null, string? footerHint = null, bool allowNonYamlSubscription = false) {
        (_ownerHwnd, _isEn, _onSaveAsync, _allowNonYamlSubscription) = (ownerHwnd, isEn, onSaveAsync, allowNonYamlSubscription);
        _tokenBrushes = [
            _fgBrush, _tokKeyBrush, _tokStrBrush, _tokNumBrush, _tokBoolBrush,
            _tokNullBrush, _tokCommentBrush, _tokDashBrush, _tokPunctBrush, _tokAnchorBrush
        ];
        TryIgnore(() => TryApplyMicaBackdrop(this));
        (Title, ExtendsContentIntoTitleBar) = (title, true);
        _lines = [.. SubSvc.NormalizeEditorLineEndings(initialRaw).Split('\n')];
        if (_lines.Count == 0) _lines.Add("");
        RecomputeMaxCols();
        static RowDefinition Row(GridLength h) => new() { Height = h };
        GridLength auto = GridLength.Auto, star = new(1, GridUnitType.Star);
        _titleBar = new() {
            Title = title, Subtitle = FormatDocSummary(),
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new("ms-appx:///Assets/app-icon.png")) }
        };
        _searchBox = CreateCompactTextBox();
        (_searchBox.PlaceholderText, _searchBox.IsSpellCheckEnabled, _searchBox.IsTextPredictionEnabled) =
            (T("Search full profile (Enter / F3)...", "搜索全文（回车 / F3 下一处）..."), false, false);
        AutomationProperties.SetName(_searchBox, T("Search profile content", "搜索配置原文"));
        _searchBox.KeyDown += (_, e) => {
            if (e.Key is not (VK.Enter or VK.Escape)) return;
            e.Handled = true;
            if (e.Key == VK.Enter) FindNext(); else FocusEditor();
        };
        var findBtn = CreateActionButton("\uE721", T("Find", "查找"), out _, out _, out _); findBtn.Click += (_, _) => FindNext();
        _formatBtn = CreateActionButton("\uE943", T("Format YAML", "格式化 YAML"), out _, out _, out _);
        _formatBtn.Click += (_, _) => _ = FormatYamlDocumentAsync();
        SetTip(_formatBtn, T("Normalize YAML indentation to 2 spaces (Ctrl+Z to undo)", "将 YAML 缩进格式化为 2 空格（Ctrl+Z 可撤销）"));
        var pasteBtn = CreateActionButton("\uE77F", T("Paste", "粘贴"), out _, out _, out _);
        pasteBtn.Click += (_, _) => { _ = PasteFromClipboardAsync(); FocusEditor(); };
        SetTip(pasteBtn, T("Paste clipboard text at cursor", "在光标处粘贴剪贴板内容"));
        (_statusMeta = Txt("", 12, subtle: true)).Margin = new(4, 0, 0, 0); UpdateCursorStatus();
        var searchRow = Cols("1*,Auto,Auto,Auto,Auto", 8, _searchBox, findBtn, _formatBtn, pasteBtn, _statusMeta); searchRow.Margin = new(16, 4, 16, 10);
        _gutterErrBg = new() {
            Width = 54, Height = RowHeight, Background = _errLineBgBrush,
            IsHitTestVisible = false, Visibility = Collapsed
        };
        _gutterErrDot = new() {
            Width = 6, Height = 6, CornerRadius = new(3), Background = _errDotBrush,
            IsHitTestVisible = false, Visibility = Collapsed
        };
        Canvas.SetLeft(_gutterErrDot, 5);
        _gutterCanvas.Children.Add(_gutterErrBg);
        _gutterCanvas.Children.Add(_gutterErrDot);
        var gutterBorder = new Border {
            Width = 54, Background = _gutterBg, BorderBrush = DividerBrush(),
            BorderThickness = new(0, 0, 1, 0), Clip = _gutterClip, Child = _gutterCanvas
        };
        gutterBorder.PointerPressed += OnGutterPointerPressed;
        _errLineHighlight = new() {
            Height = RowHeight, Background = _errLineBgBrush, BorderBrush = _errBorderBrush,
            BorderThickness = new(2, 0, 0, 0), HorizontalAlignment = HAlign.Stretch,
            VerticalAlignment = VAlign.Top, IsHitTestVisible = false, Visibility = Collapsed
        };
        _codeCanvas = new() { IsHitTestVisible = false, RenderTransform = _codeTranslate };
        (_measureTb = MakeEditorTb(12.5, _fgBrush, 0, -1000)).Opacity = 0; _codeCanvas.Children.Add(_measureTb);
        _caretBar = new() {
            Width = 2, Height = RowHeight - 2, CornerRadius = new(1), Background = _fgBrush,
            IsHitTestVisible = false, HorizontalAlignment = HAlign.Left, VerticalAlignment = VAlign.Top, Visibility = Collapsed
        };
        _imeProxy = new() {
            Opacity = 0, Width = 2, Height = RowHeight, MinWidth = 0, MinHeight = 0, Padding = new(0),
            BorderThickness = new(0), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            HorizontalAlignment = HAlign.Left, VerticalAlignment = VAlign.Top
        };
        AutomationProperties.SetName(_imeProxy, T("Profile content editor", "配置原文编辑区"));
        _imeProxy.TextCompositionStarted += (_, _) => _imeComposing = true;
        _imeProxy.TextCompositionEnded += OnImeCompositionEnded;
        _imeProxy.TextChanged += (_, _) => { if (!_suppressProxyText && !_imeComposing) FlushImeProxyText(); };
        _imeProxy.PreviewKeyDown += OnEditorPreviewKeyDown;
        _imeProxy.Paste += OnImePaste;
        _imeProxy.GotFocus += (_, _) => SetEditorFocus(true); _imeProxy.LostFocus += (_, _) => SetEditorFocus(false);
        var ctxMenu = BuildContextMenu(); _pointerOverlay = new() { Background = BrushOf(Color.FromArgb(1, 0, 0, 0)) };
        _pointerOverlay.PointerPressed += OnCodePointerPressed; _pointerOverlay.PointerMoved += OnCodePointerMoved;
        _pointerOverlay.PointerReleased += OnCodePointerReleased;
        _pointerOverlay.PointerCaptureLost += (_, _) => _dragging = false; _pointerOverlay.DoubleTapped += OnCodeDoubleTapped;
        _pointerOverlay.ContextRequested += (_, a) => OnContextRequested(ctxMenu, a);
        var codeHost = new CodeSurfaceGrid {
            Background = _editorBg, Clip = _codeClip,
            Children = { _imeProxy, _errLineHighlight, _codeCanvas, _caretBar, _pointerOverlay }
        };
        codeHost.SizeChanged += OnCodeHostSizeChanged;
        _vBar = MakeScrollBar(Orientation.Vertical, 3, _visRows, _visRows, v => OnBarScroll(false, v));
        _hBar = MakeScrollBar(Orientation.Horizontal, 8, 40, _visCols, v => OnBarScroll(true, v));
        var editorShell = new Grid { Background = _editorBg, RowDefinitions = { Row(star), Row(auto) } };
        InitCols(editorShell, "54,1*,Auto", 0, gutterBorder, codeHost, _vBar);
        SetPos(_hBar, 1, 0, 2); editorShell.Children.Add(_hBar);
        editorShell.PointerWheelChanged += OnEditorWheelChanged;
        var editorCard = MakeSubPanel(editorShell, new(0), 8); editorCard.Margin = new(16, 0, 16, 10);
        _jumpToErrorBtn = CreateActionButton(null, T("Jump to line", "跳转至该行"), out _, out _, out _);
        _jumpToErrorBtn.Click += (_, _) => JumpToActiveDiagnostic();
        _errorBar.Closed += (_, _) => _errorBar.Visibility = Collapsed;
        _errorBar.PointerPressed += OnErrorBarPointerPressed;
        var hintText = !string.IsNullOrWhiteSpace(footerHint) ? footerHint
            : T("Applied on save · Ctrl+F Find · F3 Next · Ctrl+Z Undo · Ctrl+S Save",
                "保存后立即应用 · Ctrl+F 搜索 · F3 下一处 · Ctrl+Z 撤销 · Ctrl+S 保存");
        var hint = Txt(hintText, 12, subtle: true, ellipsis: true); SetTip(hint, hintText);
        var saveLbl = !string.IsNullOrWhiteSpace(saveButtonText) ? saveButtonText : T("Save", "保存");
        _saveBtn = CreateActionButton(null, saveLbl, out _, out _, out _, accent: true);
        var closeBtn = CreateActionButton(null, T("Close", "关闭"), out _, out _, out _);
        _saveBtn.MinWidth = closeBtn.MinWidth = 88;
        _saveBtn.Click += (_, _) => _ = SaveAsync(); closeBtn.Click += (_, _) => BeginClose(false);
        var footer = VStack(8, _errorBar, Cols("1*,Auto,Auto", 8, hint, _saveBtn, closeBtn)); footer.Margin = new(16, 0, 16, 14);
        _rootGrid = new() {
            RequestedTheme = IsHighContrast ? ElementTheme.Default : (isDark ? ElementTheme.Dark : ElementTheme.Light),
            RowDefinitions = { Row(auto), Row(auto), Row(star), Row(auto) }, Children = { _titleBar, searchRow, editorCard, footer }
        };
        Grid.SetRow(searchRow, 1); Grid.SetRow(editorCard, 2);
        Grid.SetRow(footer, 3);
        _rootGrid.ActualThemeChanged += (_, _) => ApplyEditorTheme(_rootGrid.ActualTheme == ElementTheme.Dark);
        _rootGrid.Loaded += OnRootLoaded; _rootGrid.PreviewKeyDown += OnRootPreviewKeyDown;
        Content = _rootGrid; SetTitleBar(_titleBar);
        Activated += (_, e) => OnWindowActivated(e.WindowActivationState != WindowActivationState.Deactivated);
        ConfigureWindowChromeAndBounds(title, isDark); ApplyEditorTheme(isDark);
    }
    private void OnImeCompositionEnded(object s, TextCompositionEndedEventArgs e) { _imeComposing = false; FlushImeProxyText(); }
    private void OnImePaste(object s, TextControlPasteEventArgs e) { e.Handled = true; _ = PasteFromClipboardAsync(); }
    private void OnCodePointerReleased(object s, PointerRoutedEventArgs e) { if (_dragging) { _dragging = false; _pointerOverlay.ReleasePointerCapture(e.Pointer); } }
    private void OnContextRequested(MenuFlyout menu, ContextRequestedEventArgs a) { FocusEditor(); ShowContextFlyoutAt(menu, _pointerOverlay, a); }
    private void OnBarScroll(bool horiz, int v) {
        if (horiz) (_wheelAccH, _leftCol) = (0, v); else (_wheelAccV, _topLine) = (0, v);
        RenderViewport();
    }
    private void SetEditorFocus(bool focused) {
        if (_editorFocused = focused) ShowCaret();
        else { _imeComposing = false; HideCaret(); }
    }
    private void OnWindowActivated(bool active) { if (!(_windowActive = active)) HideCaret(); else if (_editorFocused) ShowCaret(); }
    private void HideCaret() { _caretTimer?.Stop(); _caretBar.Visibility = Collapsed; }
    private void ShowCaret() { ResetCaretBlink(); UpdateCaretAndImeVisual(); }
    private void MeasureCharPx() { if (MeasurePrefixPx("MMMMMMMMMM", 10) is > 20 and var w) _charPx = w / 10.0; }
    private void OnRootLoaded(object sender, RoutedEventArgs e) {
        if (!_xamlRootSub && _rootGrid.XamlRoot is { } xr) {
            (_xamlRootSub, _lastRasterScale) = (true, xr.RasterizationScale); xr.Changed += OnEditorXamlRootChanged;
        }
        var prevPx = _charPx; MeasureCharPx();
        if (_rendered.DocVer != _docVersion || Abs(_charPx - prevPx) > 0.05) RenderViewport(force: true);
        ScheduleLiveValidation();
        FocusEditor();
    }
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e) {
        if (_imeComposing) return;
        var ctrl = IsKeyDown(VK.Control) && !IsKeyDown(VK.Menu);
        if (ctrl && e.Key == VK.F) { e.Handled = true; FocusSearchBox(); } else if (ctrl && e.Key == VK.S) { e.Handled = true; _ = SaveAsync(); } else if (e.Key == VK.F3) { e.Handled = true; FindNext(); }
    }
    private void FocusSearchBox() { _searchBox.Focus(FocusState.Programmatic); _searchBox.SelectAll(); }
    private static TextBlock MakeEditorTb(double size, Brush fg, double left, double top, bool gutter = false) {
        var tb = new TextBlock {
            FontFamily = EditorFont, FontSize = size, Foreground = fg,
            IsColorFontEnabled = false, IsHitTestVisible = false
        };
        if (gutter) (tb.Width, tb.TextAlignment) = (44, TextAlignment.Right);
        Canvas.SetLeft(tb, left); Canvas.SetTop(tb, top);
        return tb;
    }
    private ScrollBar MakeScrollBar(Orientation o, double small, double large, double vp, Action<int> onChanged) {
        var bar = new ScrollBar {
            Orientation = o, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, SmallChange = small,
            LargeChange = large, ViewportSize = vp, HorizontalAlignment = o == Orientation.Vertical ? HAlign.Right : HAlign.Stretch,
            VerticalAlignment = o == Orientation.Horizontal ? VAlign.Bottom : VAlign.Stretch
        };
        bar.ValueChanged += (_, e) => { if (!_suppressBars) onChanged((int)Round(e.NewValue)); };
        return bar;
    }
    private MenuFlyout BuildContextMenu() {
        var menu = new MenuFlyout();
        MenuFlyoutItem Add(string zh, string en, string g, Action a) {
            var it = MakeMenuItem(T(en, zh), g, a);
            menu.Items.Add(it); return it;
        }
        MenuFlyoutItem undo = Add("撤销", "Undo", "\uE7A7", () => UndoOrRedo(false)), redo = Add("重做", "Redo", "\uE7A6", () => UndoOrRedo(true));
        menu.Items.Add(new MenuFlyoutSeparator());
        var cut = Add("剪切", "Cut", "\uE8C6", () => CopySelection(true));
        var copy = Add("复制", "Copy", "\uE8C8", () => CopySelection(false));
        Add("粘贴", "Paste", "\uE77F", () => _ = PasteFromClipboardAsync());
        var del = Add("删除", "Delete", "\uE74D", () => { if (HasSelection) HandleBackspaceOrDelete(true); });
        menu.Items.Add(new MenuFlyoutSeparator()); Add("全选", "Select All", "\uE8B3", SelectAll);
        menu.Opening += (_, _) => {
            (undo.IsEnabled, redo.IsEnabled) = (_undo.Count > 0, _redo.Count > 0);
            cut.IsEnabled = copy.IsEnabled = del.IsEnabled = HasSelection;
        };
        menu.Closed += (_, _) => FocusEditor(); return menu;
    }
    private void ApplyEditorTheme(bool isDark) {
        if (_closing) return;
        var hc = IsHighContrast;
        var nextReq = hc ? ElementTheme.Default : (isDark ? ElementTheme.Dark : ElementTheme.Light);
        if (_rootGrid.RequestedTheme != nextReq) _rootGrid.RequestedTheme = nextReq;
        static Color C(uint v) => Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        static Color Res(string k, uint fb) => Application.Current.Resources.TryGetValue(k, out var v) && v is Color c ? c : C(fb);
        var hcWin = hc ? Res("SystemColorWindowColor", isDark ? 0xFF000000u : 0xFFFFFFFFu) : default;
        var hcText = hc ? Res("SystemColorWindowTextColor", isDark ? 0xFFFFFFFFu : 0xFF000000u) : default;
        var hcGray = hc ? Res("SystemColorGrayTextColor", 0xFF808080u) : default;
        var hcLink = hc ? Res("SystemColorHotlightColor", 0xFF0078D7u) : default;
        var hcHi = hc ? Res("SystemColorHighlightColor", 0xFF0078D7u) : default;
        (_editorBg.Color, _gutterBg.Color, _selBrush.Color, _fgBrush.Color, _subtleBrush.Color) = hc
            ? (hcWin, hcWin, hcHi, hcText, hcGray)
            : isDark ? (C(0xD816181Du), C(0xB41C1E24u), C(0xA5264F78u), C(0xFFF1F5F9u), C(0xFFA1A1AAu))
                     : (C(0xF4FFFFFFu), C(0xD7F6F8FBu), C(0xAA99CEFFu), C(0xFF18181Bu), C(0xFF71717Au));
        (_tokKeyBrush.Color, _tokStrBrush.Color, _tokNumBrush.Color, _tokBoolBrush.Color, _tokNullBrush.Color,
            _tokCommentBrush.Color, _tokDashBrush.Color, _tokPunctBrush.Color, _tokAnchorBrush.Color) = hc
            ? (hcLink, hcText, hcLink, hcLink, hcGray, hcGray, hcHi, hcGray, hcLink)
            : isDark ? (C(0xFF74D1FFu), C(0xFFA7F3D0u), C(0xFFFFAC9Fu), C(0xFFA3C9FFu), C(0xFFC4B5FDu),
                        C(0xFF8E99A8u), C(0xFFFCD34Du), C(0xFF94A3B8u), C(0xFFF9A8D4u))
                     : (C(0xFF005A9Eu), C(0xFF0E700Eu), C(0xFFB45309u), C(0xFF4F46E5u), C(0xFF7C3AEDu),
                        C(0xFF6B7280u), C(0xFFB91C1Cu), C(0xFF64748Bu), C(0xFFBE185Du));
        (_errLineBgBrush.Color, _errBorderBrush.Color, _errDotBrush.Color, _errTextBrush.Color) = hc
            ? (Color.FromArgb(56, hcHi.R, hcHi.G, hcHi.B), hcHi, hcHi, hcHi)
            : isDark ? (C(0x4093000Au), C(0xFFFFB4ABu), C(0xFFFFB4ABu), C(0xFFFFB4ABu))
                     : (C(0x22D13438u), C(0xFFC42B1Cu), C(0xFFC42B1Cu), C(0xFFC42B1Cu));
        TryIgnore(() => ApplyTitleBarButtonColors(AppWindow, isDark));
    }
    private void OnEditorXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) {
        if (_closing || Abs(sender.RasterizationScale - _lastRasterScale) <= 0.005) return;
        _lastRasterScale = sender.RasterizationScale;
        (_lastMeasuredText, _caretCache) = ("", (-1, -1, -1, -1, -1));
        MeasureCharPx(); RenderViewport(force: true);
    }
    private void ConfigureWindowChromeAndBounds(string title, bool isDark) {
        Closed += (_, _) => {
            StopAndRestoreOwner(); _tcs.TrySetResult(false);
            if (_xamlRootSub && _rootGrid.XamlRoot is { } xr) TryIgnore(() => xr.Changed -= OnEditorXamlRootChanged);
            _xamlRootSub = false; if (_hwnd != 0) ActiveWindows.TryRemove(_hwnd, out _);
        };
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.Closing += OnAppWindowClosing;
        TryIgnore(() => {
            AppWindow.Title = title;
            TryApplyWindowIcon(AppWindow);
            if (AppWindow.Presenter is OverlappedPresenter p) (p.IsResizable, p.IsMaximizable, p.IsMinimizable) = (true, true, false);
            ApplyTitleBarButtonColors(AppWindow, isDark);
            static double ScaleOf(nint h) => Max(96u, h != 0 ? W32.GetDpiForWindow(h) : W32.GetDpiForSystem()) / 96.0;
            var scale = ScaleOf(_ownerHwnd); W32.RECT ow = default;
            var hasOwner = _ownerHwnd != 0 && W32.GetWindowRect(_ownerHwnd, out ow);
            var owR = new RectInt32(ow.Left, ow.Top, Max(1, ow.Right - ow.Left), Max(1, ow.Bottom - ow.Top));
            var work = (hasOwner ? DisplayArea.GetFromRect(owR, DisplayAreaFallback.Primary)
                : DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary))?.WorkArea ?? new RectInt32(0, 0, 1920, 1080);
            var anchor = hasOwner ? owR : work;
            void Center(double s) {
                int pad = (int)Round(40 * s), w = Min((int)Round(880 * s), Max((int)Round(560 * s), work.Width - pad)),
                    h = Min((int)Round(640 * s), Max((int)Round(420 * s), work.Height - pad));
                AppWindow.MoveAndResize(new(
                    Clamp(anchor.X + (anchor.Width - w) / 2, work.X, Max(work.X, work.X + work.Width - w)),
                    Clamp(anchor.Y + (anchor.Height - h) / 2, work.Y, Max(work.Y, work.Y + work.Height - h)), w, h));
            }
            Center(scale); if (_hwnd != 0 && ScaleOf(_hwnd) is var actual && Abs(actual - scale) > 0.01) Center(actual);
            if (_hwnd != 0 && _ownerHwnd != 0) W32.SetWindowLongPtrW(_hwnd, W32.GWLP_HWNDPARENT, _ownerHwnd);
        });
    }
    private void OnAppWindowClosing(AppWindow s, AppWindowClosingEventArgs e) { if (_saving) e.Cancel = true; else StopAndRestoreOwner(); }
    private void StopAndRestoreOwner() {
        (_closing, _imeComposing) = (true, false); _caretTimer?.Stop(); CancelValidation(); CancelFormat();
        if (!_ownerDisabled || _ownerHwnd == 0) return;
        _ownerDisabled = false; W32.EnableWindow(_ownerHwnd, true);
        if (W32.IsWindowVisible(_ownerHwnd)) W32.SetForegroundWindow(_ownerHwnd);
    }
    private void BeginClose(bool saved, bool force = false) {
        if (_closing || (_saving && !saved && !force)) return;
        if (force) _saving = false;
        _tcs.TrySetResult(saved);
        StopAndRestoreOwner(); TryIgnore(Close);
    }
    private void FocusEditor() { if (!_closing) _imeProxy.Focus(FocusState.Programmatic); }
    private void CommitCursorVisual() { UpdateCursorStatus(); RenderViewport(); }
    private static int MeasureColsFast(string line) => line.Length == 0 ? 0
        : line.AsSpan().IndexOfAnyExceptInRange('\u0020', '\u007E') < 0 ? line.Length : SubSvc.MeasureVisualCols(line);
    private void RecomputeMaxCols() {
        var max = 0; string? prev = null;
        for (var i = 0; i < _lines.Count; i++) {
            var line = _lines[i]; if (line.Length * 2 <= max || ReferenceEquals(line, prev)) continue;
            prev = line; if (MeasureColsFast(line) is var cols && cols > max) max = cols;
        }
        _maxCols = max;
    }
    private string FormatDocSummary() {
        var kb = Max(1, (_lines.Sum(static l => l.Length + 1) + 1023) / 1024);
        return T($"{_lines.Count:N0} lines · {kb:N0} KB", $"共 {_lines.Count:N0} 行 · {kb:N0} KB");
    }
    private void UpdateCursorStatus() {
        var col = SubSvc.CharOffsetToVisualCol(_lines[_cursor.Line], _cursor.Char) + 1;
        _statusMeta.Text = T($"Ln {_cursor.Line + 1:N0}, Col {col:N0}", $"行 {_cursor.Line + 1:N0}, 列 {col:N0}");
    }
    private void EnsureRealizedRows(int count) {
        for (var r = _slots.Count; r < count; r++) {
            var g = MakeEditorTb(11.5, _subtleBrush, 2, r * RowHeight + 2, gutter: true);
            var sr = new Border {
                Height = RowHeight, CornerRadius = new(2), Background = _selBrush,
                Visibility = Collapsed, IsHitTestVisible = false
            };
            Canvas.SetTop(sr, r * RowHeight);
            var c = MakeEditorTb(12.5, _fgBrush, TextPadX, r * RowHeight + 1);
            _gutterCanvas.Children.Add(g); _codeCanvas.Children.Add(sr);
            _codeCanvas.Children.Add(c); _slots.Add(new(g, sr, c));
        }
    }
    private void OnCodeHostSizeChanged(object sender, SizeChangedEventArgs e) {
        (_codeHostW, _codeHostH) = (Max(120.0, e.NewSize.Width), Max(RowHeight, e.NewSize.Height));
        (_codeClip.Rect, _gutterClip.Rect) = (new(0, 0, e.NewSize.Width, e.NewSize.Height), new(0, 0, 54, e.NewSize.Height));
        var nextVis = Clamp((int)Ceiling(_codeHostH / RowHeight), 1, MaxPoolRows);
        EnsureRealizedRows(nextVis);
        for (var r = 0; r < _slots.Count; r++) {
            var s = _slots[r]; s.Gutter.Visibility = s.Code.Visibility = r < nextVis ? Visibility.Visible : Collapsed;
            if (r >= nextVis) (s.Sel.Visibility, s.LineRef, s.AnchorCol) = (Collapsed, null, -1);
        }
        (_visRows, _visCols) = (nextVis, Max(16, (int)((_codeHostW - TextPadX) / _charPx)));
        _sliceCols = (int)Ceiling(_codeHostW / Max(4.5, _charPx * 0.85)) + HChunkStride + 12;
        RenderViewport(force: true);
    }
    private static (int Start, int End, string Text) SliceLine(string line, int anchorCol, int sliceCols) {
        if (line.Length == 0 || (anchorCol > 0 && 2L * line.Length <= anchorCol)) return (line.Length, line.Length, "");
        if (anchorCol == 0 && 2L * line.Length <= sliceCols && !line.Contains('\t')) return (0, line.Length, line);
        if (line.AsSpan().IndexOfAnyExceptInRange('\u0020', '\u007E') < 0) {
            if (anchorCol >= line.Length) return (line.Length, line.Length, "");
            var end = Min(line.Length, anchorCol + sliceCols);
            return (anchorCol, end, anchorCol == 0 && end == line.Length ? line : line[anchorCol..end]);
        }
        var txt = SubSvc.SliceVisualCols(line, anchorCol, sliceCols, out var sc, out var ec); return (sc, ec, txt);
    }
    private void SyncBar(ScrollBar bar, ref (int Max, int Pos, int Page) st, int max, int pos, int page, int large) {
        _suppressBars = true;
        try {
            if (max != st.Max || page != st.Page) { (bar.Maximum, bar.ViewportSize, bar.LargeChange, st.Max, st.Page) = (max, page, large, max, page); SetVis(bar, max > 0); }
            if (pos != st.Pos) (bar.Value, st.Pos) = (pos, pos);
        } finally { _suppressBars = false; }
    }
    private static void CoalesceWhitespaceRuns(string text, List<YamlTokenSpan> tokens) {
        if (tokens.Count <= 1) return;
        var span = text.AsSpan();
        var write = 0;
        for (var i = 0; i < tokens.Count; i++) {
            var cur = tokens[i];
            if (write > 0) {
                var prev = tokens[write - 1];
                if (prev.Start + prev.Length == cur.Start) {
                    if (prev.Kind == cur.Kind || (cur.Kind == YamlTokenKind.Plain && span.Slice(cur.Start, cur.Length).IsWhiteSpace())) {
                        tokens[write - 1] = new(prev.Start, prev.Length + cur.Length, prev.Kind);
                        continue;
                    }
                    if (prev.Kind == YamlTokenKind.Plain && span.Slice(prev.Start, prev.Length).IsWhiteSpace()) {
                        tokens[write - 1] = new(prev.Start, prev.Length + cur.Length, cur.Kind);
                        continue;
                    }
                }
            }
            tokens[write++] = cur;
        }
        if (write < tokens.Count) tokens.RemoveRange(write, tokens.Count - write);
    }

    private void RenderViewport(bool force = false) {
        EnsureRealizedRows(_visRows);
        int maxTop = Max(0, _lines.Count - _visRows), maxLeft = Max(0, _maxCols - _visCols + 8);
        (_topLine, _leftCol) = (Clamp(_topLine, 0, maxTop), Clamp(_leftCol, 0, maxLeft));
        SyncBar(_vBar, ref _vState, maxTop, _topLine, _visRows, _visRows);
        SyncBar(_hBar, ref _hState, maxLeft, _leftCol, _visCols, Max(8, _visCols / 2));
        var anchorCol = AnchorColOf(_leftCol); _codeTranslate.X = -(_leftCol - anchorCol) * _charPx;
        bool docCh = _docVersion != _rendered.DocVer, topCh = force || docCh || _topLine != _rendered.Top,
            colsCh = _sliceCols != _rendered.SliceCols, sliceCh = topCh || anchorCol != _rendered.Anchor || colsCh;
        if (docCh) _titleBar.Subtitle = FormatDocSummary();
        if (topCh)
            for (var r = 0; r < _visRows; r++) _slots[r].Gutter.Text = _topLine + r < _lines.Count ? $"{_topLine + r + 1}" : "";
        if (sliceCh) {
            string? prevLine = null; (int S, int E, string T) prevRes = default; var prevTokenized = false;
            for (var r = 0; r < _visRows; r++) {
                var slot = _slots[r]; var idx = _topLine + r;
                if (idx >= _lines.Count) {
                    _tokenScratch.Clear();
                    slot.SetSlice(null, anchorCol, 0, 0, "", _tokenScratch, _tokenBrushes);
                    continue;
                }
                var line = _lines[idx];
                if (!colsCh && ReferenceEquals(slot.LineRef, line) && slot.AnchorCol == anchorCol) {
                    if (!ReferenceEquals(line, prevLine)) (prevLine, prevRes, prevTokenized) = (line, (slot.Start, slot.End, slot.Text), false);
                } else {
                    var sameAsPrev = prevLine != null && ReferenceEquals(line, prevLine);
                    var res = sameAsPrev ? prevRes : SliceLine(line, anchorCol, _sliceCols);
                    if (!sameAsPrev || !prevTokenized) {
                        if (res.Item3.Length == 0) {
                            _tokenScratch.Clear();
                        } else if (line.Length > MaxHighlightedLineLength) {
                            _tokenScratch.Clear();
                            _tokenScratch.Add(new(0, res.Item3.Length, YamlTokenKind.Plain));
                        } else {
                            YamlEditorSupport.TokenizeSlice(line, res.Item1, res.Item2, res.Item3, _tokenScratch);
                            CoalesceWhitespaceRuns(res.Item3, _tokenScratch);
                            if (_tokenScratch.Count > MaxInlineRunsPerRow) {
                                _tokenScratch.Clear();
                                _tokenScratch.Add(new(0, res.Item3.Length, YamlTokenKind.Plain));
                            }
                        }
                        prevTokenized = true;
                    }
                    slot.SetSlice(line, anchorCol, res.Item1, res.Item2, res.Item3, _tokenScratch, _tokenBrushes);
                    (prevLine, prevRes) = (line, res);
                }
            }
        }
        if (HasSelection || _hadSelection) RenderSelection(anchorCol, sliceCh);
        UpdateErrorMarkerVisuals();
        _rendered = (_topLine, anchorCol, _docVersion, _sliceCols); UpdateCaretAndImeVisual();
    }
    private void RenderSelection(int anchorCol, bool sliceChanged) {
        if (!HasSelection) {
            for (var r = 0; r < _visRows; r++) _slots[r].Sel.Visibility = Collapsed;
            (_hadSelection, _renderedSelA, _renderedSelB) = (false, (-1, -1), (-1, -1)); return;
        }
        if (!sliceChanged && _anchor == _renderedSelA && _cursor == _renderedSelB) return;
        _hadSelection = true; var (s0, s1) = OrderedSelection();
        for (var r = 0; r < _visRows; r++) {
            var slot = _slots[r]; var idx = _topLine + r;
            if (idx >= _lines.Count || idx < s0.Line || idx > s1.Line || (anchorCol > 0 && slot.Text.Length == 0)) { slot.Sel.Visibility = Collapsed; continue; }
            double XOf(int c) => c <= slot.Start ? 0 : MeasurePrefixPx(slot.Text, Min(slot.Text.Length, c - slot.Start));
            int c0 = idx == s0.Line ? s0.Char : 0, c1 = idx == s1.Line ? s1.Char : _lines[idx].Length;
            double x1 = TextPadX + XOf(c0), x2 = TextPadX + XOf(c1) + (c1 >= slot.End && idx < s1.Line ? _charPx : 0);
            SetVis(slot.Sel, x2 > x1 + 0.5);
            if (x2 > x1 + 0.5) { Canvas.SetLeft(slot.Sel, x1); slot.Sel.Width = x2 - x1; }
        }
        (_renderedSelA, _renderedSelB) = (_anchor, _cursor);
    }
    private double MeasurePrefixPx(string disp, int count) {
        if (count <= 0 || string.IsNullOrEmpty(disp)) return 0;
        var c = Min(count, disp.Length); var text = c == disp.Length ? disp : disp[..c];
        if (string.Equals(text, _lastMeasuredText, StringComparison.Ordinal)) return _lastMeasuredWidth;
        _measureTb.Text = text; _measureTb.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        _lastMeasuredText = text; return _lastMeasuredWidth = _measureTb.DesiredSize.Width;
    }
    private void UpdateCaretAndImeVisual() {
        var r = _cursor.Line - _topLine;
        if (r < 0 || r >= _visRows) { _caretBar.Visibility = Collapsed; return; }
        var anchorCol = Max(0, _rendered.Anchor);
        var key = (_cursor.Line, _cursor.Char, anchorCol, _sliceCols, _docVersion);
        if (key != _caretCache) {
            var slot = _slots[r];
            var before = anchorCol > 0 && slot.Text.Length == 0
                && SubSvc.CharOffsetToVisualCol(_lines[_cursor.Line], _cursor.Char) < anchorCol;
            _cachedCaretStripX = !before && _cursor.Char >= slot.Start && _cursor.Char <= slot.End
                ? TextPadX + MeasurePrefixPx(slot.Text, _cursor.Char - slot.Start) : -1000;
            _caretCache = key;
        }
        double cx = _cachedCaretStripX - (_leftCol - anchorCol) * _charPx, cy = r * RowHeight;
        var inBounds = _cachedCaretStripX >= 0 && cx >= 0 && cx <= _codeHostW + 2 && cy >= 0 && cy < _codeHostH;
        if (!_editorFocused || !_windowActive || !inBounds) { _caretBar.Visibility = Collapsed; return; }
        static void MoveMargin(FrameworkElement el, ref (double X, double Y) last, double x, double y, double dy, double eps) { if (!(Abs(x - last.X) <= eps && Abs(y - last.Y) <= eps)) { el.Margin = new(x, y + dy, 0, 0); last = (x, y); } }
        MoveMargin(_caretBar, ref _lastCaretPos, cx, cy, 1, 0.25); SetVis(_caretBar, _caretBlinkOn);
        MoveMargin(_imeProxy, ref _lastImePos,
            Clamp(cx, 0, Max(0, _codeHostW - 4)), Clamp(cy, 0, Max(0, _codeHostH - RowHeight)), 0, 0.5);
    }
    private void ResetCaretBlink() {
        _caretBlinkOn = true;
        if (_caretTimer == null) {
            (_caretTimer = DispatcherQueue.CreateTimer()).Interval = TimeSpan.FromMilliseconds(530);
            _caretTimer.Tick += (_, _) => {
                if (_closing || !_editorFocused || !_windowActive) _caretTimer?.Stop();
                else { _caretBlinkOn = !_caretBlinkOn; UpdateCaretAndImeVisual(); }
            };
        }
        _caretTimer.Stop(); _caretTimer.Start();
    }
    private (int Line, int Char) HitTest(double x, double y) {
        var line = Clamp(_topLine + Max(0, (int)Floor(y / RowHeight)), 0, _lines.Count - 1);
        var anchorCol = AnchorColOf(_leftCol); var (start, _, text) = SliceLine(_lines[line], anchorCol, _sliceCols);
        var targetPx = (x - TextPadX) + (_leftCol - anchorCol) * _charPx;
        if (text.Length == 0 || targetPx <= 0) return (line, start);
        if (targetPx >= MeasurePrefixPx(text, text.Length)) return (line, Clamp(start + text.Length, 0, _lines[line].Length));
        _clusterBounds.Clear(); _clusterBounds.Add(0);
        for (var pos = 0; pos < text.Length;) _clusterBounds.Add(pos = SubSvc.NextClusterEnd(text, pos));
        double Px(int idx) => MeasurePrefixPx(text, _clusterBounds[idx]);
        int lo = 0, hi = _clusterBounds.Count - 1;
        while (lo < hi) { var mid = (lo + hi + 1) >> 1; (lo, hi) = Px(mid) <= targetPx ? (mid, hi) : (lo, mid - 1); }
        var chosen = lo + 1 < _clusterBounds.Count && targetPx - Px(lo) > Px(lo + 1) - targetPx
            ? _clusterBounds[lo + 1] : _clusterBounds[lo];
        return (line, Clamp(start + chosen, 0, _lines[line].Length));
    }
    private void OnCodePointerPressed(object sender, PointerRoutedEventArgs e) {
        var pt = e.GetCurrentPoint(_pointerOverlay); if (!pt.Properties.IsLeftButtonPressed) return;
        e.Handled = true; FocusEditor();
        _cursor = HitTest(pt.Position.X, pt.Position.Y);
        if (!IsKeyDown(VK.Shift)) _anchor = _cursor;
        _dragging = true; _pointerOverlay.CapturePointer(e.Pointer);
        ResetCaretBlink(); CommitCursorVisual();
    }
    private void OnCodePointerMoved(object sender, PointerRoutedEventArgs e) {
        if (!_dragging) return;
        var pt = e.GetCurrentPoint(_pointerOverlay);
        if (!pt.Properties.IsLeftButtonPressed) { _dragging = false; return; }
        e.Handled = true; var pos = pt.Position;
        int dy = pos.Y < 0 && _topLine > 0 ? -1 : pos.Y > _codeHostH ? 1 : 0,
            dx = pos.X < 0 && _leftCol > 0 ? -4 : pos.X > _codeHostW ? 4 : 0;
        (_topLine, _leftCol) = (_topLine + dy, Max(0, _leftCol + dx));
        var hit = HitTest(Clamp(pos.X, 0, _codeHostW), Clamp(pos.Y, 0, _codeHostH));
        if (hit != _cursor || dy != 0 || dx != 0) { _cursor = hit; CommitCursorVisual(); }
    }
    private void OnCodeDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) {
        e.Handled = true; FocusEditor();
        var (l, c) = HitTest(e.GetPosition(_pointerOverlay).X, e.GetPosition(_pointerOverlay).Y);
        var s = _lines[l]; int a = Clamp(c, 0, s.Length), b = a;
        static bool IsWord(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '-';
        while (a > 0 && IsWord(s[a - 1])) a--;
        while (b < s.Length && IsWord(s[b])) b++;
        if (a == b && b < s.Length) b = SubSvc.NextClusterEnd(s, b);
        (_anchor, _cursor) = ((l, a), (l, b)); CommitCursorVisual();
    }
    private void OnEditorWheelChanged(object sender, PointerRoutedEventArgs e) {
        var p = e.GetCurrentPoint(_pointerOverlay).Properties; if (p.MouseWheelDelta == 0) return;
        e.Handled = true;
        var horiz = p.IsHorizontalMouseWheel || e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift);
        ref var acc = ref (horiz ? ref _wheelAccH : ref _wheelAccV);
        acc += horiz ? (p.IsHorizontalMouseWheel ? p.MouseWheelDelta : -p.MouseWheelDelta) / 12.0 : -p.MouseWheelDelta / 40.0;
        var step = (int)Truncate(acc); if (step == 0) return;
        acc -= step;
        if (horiz) _leftCol += step; else _topLine += step;
        RenderViewport();
    }
    private void FlushImeProxyText() {
        if (_closing || _saving || _suppressProxyText || string.IsNullOrEmpty(_imeProxy.Text)) return;
        var text = _imeProxy.Text; _suppressProxyText = true;
        try { _imeProxy.Text = ""; } finally { _suppressProxyText = false; }
        InsertText(text);
    }

    private (int Line, int Char) StepCursor((int Line, int Char) p, bool forward) => forward
        ? (p.Char < _lines[p.Line].Length ? (p.Line, SubSvc.NextClusterEnd(_lines[p.Line], p.Char))
            : p.Line + 1 < _lines.Count ? (p.Line + 1, 0) : p)
        : (p.Char > 0 ? (p.Line, SubSvc.PrevClusterStart(_lines[p.Line], p.Char))
            : p.Line > 0 ? (p.Line - 1, _lines[p.Line - 1].Length) : p);

    private void OnEditorPreviewKeyDown(object sender, KeyRoutedEventArgs e) {
        if (_imeComposing) return;
        bool ctrl = IsKeyDown(VK.Control) && !IsKeyDown(VK.Menu), shift = IsKeyDown(VK.Shift), handled = true;
        switch (ctrl, e.Key) {
            case (true, VK.A): SelectAll(); break;
            case (true, VK.C or VK.X): CopySelection(e.Key == VK.X); break;
            case (true, VK.V): _ = PasteFromClipboardAsync(); break;
            case (true, VK.Z or VK.Y): UndoOrRedo(e.Key == VK.Y || shift); break;
            case (true, VK.Home): MoveCursor((0, 0), shift); break;
            case (true, VK.End): MoveCursor((_lines.Count - 1, _lines[^1].Length), shift); break;
            case (false, VK.Escape): HandleEscape(); break;
            case (false, VK.Enter): InsertText("\n"); break;
            case (false, VK.Tab): InsertText("  "); break;
            case (false, VK.Back or VK.Delete): HandleBackspaceOrDelete(e.Key == VK.Back); break;
            case (false, VK.Left or VK.Right):
                var right = e.Key == VK.Right;
                MoveCursor(!shift && HasSelection ? (right ? OrderedSelection().End : OrderedSelection().Start)
                    : StepCursor(_cursor, right), shift); break;
            case (false, VK.Up or VK.Down): MoveVertical(e.Key == VK.Up ? -1 : 1, shift); break;
            case (false, VK.PageUp or VK.PageDown): MoveVertical((e.Key == VK.PageUp ? -1 : 1) * Max(1, _visRows - 1), shift); break;
            case (false, VK.Home): MoveCursor((_cursor.Line, 0), shift); break;
            case (false, VK.End): MoveCursor((_cursor.Line, _lines[_cursor.Line].Length), shift); break;
            default: handled = false; break;
        }
        if (handled) e.Handled = true;
    }
    private void HandleEscape() {
        if (HasSelection) { _anchor = _cursor; RenderViewport(); } else BeginClose(false);
    }
    private void MoveCursor((int Line, int Char) target, bool extend) {
        (_cursor, _anchor) = (target, extend ? _anchor : target);
        ResetCaretBlink(); EnsureCursorVisible();
    }
    private void MoveVertical(int delta, bool extend) {
        var nl = Clamp(_cursor.Line + delta, 0, _lines.Count - 1);
        var col = SubSvc.CharOffsetToVisualCol(_lines[_cursor.Line], _cursor.Char);
        MoveCursor((nl, SubSvc.VisualColToCharOffset(_lines[nl], col)), extend);
    }
    private ((int Line, int Char) Start, (int Line, int Char) End) OrderedSelection() =>
        _anchor.Line < _cursor.Line || (_anchor.Line == _cursor.Line && _anchor.Char <= _cursor.Char)
            ? (_anchor, _cursor) : (_cursor, _anchor);
    private void ApplyLinesPatch(int at, int rem, string[] rep) {
        if (rem == rep.Length)
            for (var i = 0; i < rep.Length; i++) _lines[at + i] = rep[i];
        else { _lines.RemoveRange(at, rem); _lines.InsertRange(at, rep); }
    }
    private static void PushPatch(List<UndoPatch> s, UndoPatch p) { if (s.Count >= MaxUndoDepth) s.RemoveAt(0); s.Add(p); }

    private void UndoOrRedo(bool redo) {
        if (_saving || _closing) return;
        var (src, dst) = redo ? (_redo, _undo) : (_undo, _redo); if (src.Count == 0) return;
        CancelFormat();
        var patch = src[^1]; src.RemoveAt(src.Count - 1);
        var cur = new string[patch.NewCount]; _lines.CopyTo(patch.At, cur, 0, patch.NewCount);
        PushPatch(dst, new(patch.At, patch.OldLines.Length, cur, _cursor, _maxCols));
        ApplyLinesPatch(patch.At, patch.NewCount, patch.OldLines);
        if (_lines.Count == 0) _lines.Add("");
        (_maxCols, _docVersion) = (patch.MaxCols, _docVersion + 1);
        var l = Clamp(patch.Cursor.Line, 0, _lines.Count - 1);
        MoveCursor((l, Clamp(patch.Cursor.Char, 0, _lines[l].Length)), false);
        ScheduleLiveValidation();
    }
    private void ReplaceRange((int Line, int Char) s0, (int Line, int Char) s1, string text) {
        if (_saving || _closing) return;
        CancelFormat();
        var prevCursor = _cursor; var oldCount = s1.Line - s0.Line + 1;
        var oldLines = new string[oldCount]; var mayShrink = false;
        for (var i = 0; i < oldCount; i++) {
            var ln = oldLines[i] = _lines[s0.Line + i]; if (!mayShrink && ln.Length * 2 >= _maxCols) mayShrink = true;
        }
        var parts = SubSvc.NormalizeEditorLineEndings(text).Split('\n');
        parts[0] = _lines[s0.Line][..s0.Char] + parts[0]; var cursorChar = parts[^1].Length;
        parts[^1] += _lines[s1.Line][s1.Char..]; _cursor = _anchor = (s0.Line + parts.Length - 1, cursorChar);
        PushPatch(_undo, new(s0.Line, parts.Length, oldLines, prevCursor, _maxCols));
        _redo.Clear(); ApplyLinesPatch(s0.Line, oldCount, parts);
        var addedMax = 0;
        for (var i = 0; i < parts.Length; i++) addedMax = Max(addedMax, MeasureColsFast(parts[i]));
        if (addedMax >= _maxCols) _maxCols = addedMax; else if (mayShrink) RecomputeMaxCols();
        _docVersion++; ResetCaretBlink();
        EnsureCursorVisible();
        ScheduleLiveValidation();
    }

    private void InsertText(string text) { var (s0, s1) = OrderedSelection(); ReplaceRange(s0, s1, text); }
    private void SelectAll() { (_anchor, _cursor) = ((0, 0), (_lines.Count - 1, _lines[^1].Length)); CommitCursorVisual(); }
    private void HandleBackspaceOrDelete(bool bs) {
        if (HasSelection) { InsertText(""); return; }
        if (StepCursor(_cursor, !bs) is var t && t != _cursor) ReplaceRange(bs ? t : _cursor, bs ? _cursor : t, "");
    }
    private void CopySelection(bool cut) {
        if (!HasSelection) return;
        var (s0, s1) = OrderedSelection(); var sb = new StringBuilder();
        for (var l = s0.Line; l <= s1.Line; l++) {
            if (l > s0.Line) sb.Append("\r\n");
            int a = l == s0.Line ? s0.Char : 0, b = l == s1.Line ? s1.Char : _lines[l].Length;
            sb.Append(_lines[l], a, b - a);
        }
        CopyText(sb.ToString()); if (cut) ReplaceRange(s0, s1, "");
    }
    private async Task PasteFromClipboardAsync() { if (!_saving && !_closing && await ReadClipboardTextAsync() is { Length: > 0 } clip && !_closing && !_saving) InsertText(clip); }
    private void EnsureCursorVisible() {
        _topLine = Clamp(_topLine, _cursor.Line - _visRows + 1, _cursor.Line);
        var col = SubSvc.CharOffsetToVisualCol(_lines[_cursor.Line], _cursor.Char);
        if (col < _leftCol) _leftCol = Max(0, col - 4);
        else if (col >= _leftCol + _visCols - 2) _leftCol = Max(0, col - _visCols + 8);
        CommitCursorVisual();
    }

    private bool FindNext(string? overrideQuery = null) {
        var q = overrideQuery ?? _searchBox.Text;
        if (string.IsNullOrEmpty(q)) { UpdateCursorStatus(); return false; }
        var same = string.Equals(q, _lastQuery, StringComparison.OrdinalIgnoreCase);
        var (_, selEnd) = OrderedSelection();
        int startL = same ? selEnd.Line : _topLine, startC = same ? selEnd.Char : 0, hitL = -1, hitC = -1;
        _lastQuery = q; var qSpan = q.AsSpan();
        for (var step = 0; step <= _lines.Count && hitL < 0; step++) {
            var l = (startL + step) % _lines.Count; var line = _lines[l];
            var st = step == 0 ? Min(startC, line.Length) : 0;
            if (line.Length - st >= qSpan.Length
                && line.AsSpan(st).IndexOf(qSpan, StringComparison.OrdinalIgnoreCase) is >= 0 and var rel
                && (step < _lines.Count || st + rel < startC)) (hitL, hitC) = (l, st + rel);
        }
        if (hitL < 0) { _statusMeta.Text = T("No match", "未找到"); return false; }
        (_anchor, _cursor) = ((hitL, hitC), (hitL, hitC + q.Length));
        _topLine = Clamp(hitL - _visRows / 2, 0, Max(0, _lines.Count - _visRows));
        var hitCol = SubSvc.CharOffsetToVisualCol(_lines[hitL], hitC);
        if (hitCol < _leftCol || hitCol + MeasureColsFast(q) > _leftCol + _visCols) _leftCol = Max(0, hitCol - 10);
        _statusMeta.Text = T($"Line {hitL + 1:N0}", $"第 {hitL + 1:N0} 行");
        RenderViewport(); return true;
    }
    private void CancelValidation() {
        var prev = Interlocked.Exchange(ref _validationCts, null);
        if (prev == null) return;
        TryIgnore(prev.Cancel);
        TryIgnore(prev.Dispose);
    }

    private void CancelFormat() {
        var prev = Interlocked.Exchange(ref _formatCts, null);
        if (prev == null) return;
        TryIgnore(prev.Cancel);
        TryIgnore(prev.Dispose);
    }

    private void ScheduleLiveValidation() {
        if (_closing) return;
        CancelValidation();
        var cts = new CancellationTokenSource();
        _validationCts = cts;
        var ct = cts.Token;
        var version = _docVersion;
        _ = RunDebouncedValidationAsync(version, ct);
    }

    private async Task RunDebouncedValidationAsync(int version, CancellationToken ct) {
        try {
            await Task.Delay(LiveValidationDebounceMs, ct);
            if (_closing || ct.IsCancellationRequested || version != _docVersion) return;
            var lineCopy = _lines.ToArray();
            var diag = await Task.Run(
                () => YamlEditorSupport.ValidateYaml(string.Join('\n', lineCopy), _isEn, _allowNonYamlSubscription, ct), ct);
            if (_closing || ct.IsCancellationRequested || version != _docVersion) return;
            ApplyDiagnostic(diag);
        } catch (OperationCanceledException) { } catch { }
    }

    private void ApplyDiagnostic(YamlDiagnostic? diag) {
        if (_closing) return;
        _activeDiag = diag;
        if (diag is { } d) {
            _errorBar.Message = d.FormatSummary(_isEn);
            _errorBar.ActionButton = d.HasLocation ? _jumpToErrorBtn : null;
            _errorBar.Visibility = Visibility.Visible;
            _errorBar.IsOpen = true;
        } else {
            _errorBar.ActionButton = null;
            _errorBar.IsOpen = false;
            _errorBar.Visibility = Collapsed;
        }
        UpdateErrorMarkerVisuals();
    }

    private void UpdateErrorMarkerVisuals() {
        var errLine = _activeDiag is { HasLocation: true } d ? d.Line - 1 : -1;
        var errRow = errLine >= 0 && errLine < _lines.Count ? errLine - _topLine : -1;
        var visible = errRow >= 0 && errRow < _visRows;
        if (!visible && _renderedErrRow < 0) return;
        if (_renderedErrRow >= 0 && _renderedErrRow < _slots.Count && _renderedErrRow != (visible ? errRow : -1))
            _slots[_renderedErrRow].Gutter.Foreground = _subtleBrush;
        if (!visible) {
            _renderedErrRow = -1;
            _gutterErrBg.Visibility = _gutterErrDot.Visibility = _errLineHighlight.Visibility = Collapsed;
            return;
        }
        if (errRow < _slots.Count && !ReferenceEquals(_slots[errRow].Gutter.Foreground, _errTextBrush))
            _slots[errRow].Gutter.Foreground = _errTextBrush;
        if (_renderedErrRow != errRow) {
            var topY = errRow * RowHeight;
            Canvas.SetTop(_gutterErrBg, topY);
            Canvas.SetTop(_gutterErrDot, topY + (RowHeight - 6.0) * 0.5);
            _errLineHighlight.Margin = new(0, topY, 0, 0);
            _gutterErrBg.Visibility = _gutterErrDot.Visibility = _errLineHighlight.Visibility = Visibility.Visible;
            _renderedErrRow = errRow;
        }
    }

    private void OnGutterPointerPressed(object sender, PointerRoutedEventArgs e) {
        if (_activeDiag is not { HasLocation: true } diag || sender is not FrameworkElement el) return;
        var pt = e.GetCurrentPoint(el);
        if (!pt.Properties.IsLeftButtonPressed) return;
        var clickedLine = _topLine + Max(0, (int)Floor(pt.Position.Y / RowHeight));
        if (clickedLine == diag.Line - 1) {
            e.Handled = true;
            JumpToDiagnostic(diag);
        }
    }

    private void OnErrorBarPointerPressed(object sender, PointerRoutedEventArgs e) {
        if (_activeDiag is not { HasLocation: true } diag) return;
        if (!e.GetCurrentPoint(_errorBar).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        JumpToDiagnostic(diag);
    }

    private void JumpToActiveDiagnostic() {
        if (_activeDiag is { HasLocation: true } diag) JumpToDiagnostic(diag);
    }

    private void JumpToDiagnostic(YamlDiagnostic diag) {
        if (_closing || _lines.Count == 0) return;
        var line = Clamp(diag.Line - 1, 0, _lines.Count - 1);
        var lineText = _lines[line];
        var ch = Clamp(Max(0, diag.Column - 1), 0, lineText.Length);
        _anchor = _cursor = (line, ch);
        _topLine = Clamp(line - _visRows / 2, 0, Max(0, _lines.Count - _visRows));
        var col = SubSvc.CharOffsetToVisualCol(lineText, ch);
        if (col < _leftCol || col >= _leftCol + _visCols - 2) _leftCol = Max(0, col - 8);
        ResetCaretBlink();
        CommitCursorVisual();
        FocusEditor();
    }

    private async Task FormatYamlDocumentAsync() {
        if (_saving || _closing || !_formatBtn.IsEnabled) return;
        CancelFormat();
        var cts = new CancellationTokenSource();
        _formatCts = cts;
        var ct = cts.Token;
        var version = _docVersion;
        var lineCopy = _lines.ToArray();
        _formatBtn.IsEnabled = false;
        try {
            var (ok, raw, formatted, err) = await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                var joined = string.Join('\n', lineCopy);
                var success = YamlEditorSupport.TryFormatYaml(joined, _isEn, out var output, out var diag, ct);
                return (success, joined, output, diag);
            }, ct);
            if (_closing || _saving || ct.IsCancellationRequested || version != _docVersion) return;
            if (!ok) {
                if (err.HasValue) ApplyDiagnostic(err);
                return;
            }
            if (!string.Equals(raw, formatted, StringComparison.Ordinal))
                ReplaceRange((0, 0), (_lines.Count - 1, _lines[^1].Length), formatted);
            else
                ApplyDiagnostic(null);
            FocusEditor();
        } catch (OperationCanceledException) {
        } finally {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _formatCts, null, cts), cts))
                TryIgnore(cts.Dispose);
            if (!_closing) _formatBtn.IsEnabled = true;
        }
    }

    private async Task SaveAsync() {
        if (_saving || _closing) return;
        CancelFormat();
        (_saving, _saveBtn.IsEnabled, _errorBar.IsOpen, _errorBar.Visibility) = (true, false, false, Collapsed);
        YamlDiagnostic? err = null;
        try { err = await _onSaveAsync(ReadNormalizedText()); } catch (Exception ex) {
            err = YamlEditorSupport.TryExtractDiagnostic(ex, _isEn, out var d) ? d : new YamlDiagnostic(0, 0, ex.Message);
        }
        if (_closing) return;
        _saving = false;
        if (!err.HasValue || string.IsNullOrEmpty(err.Value.Message)) BeginClose(true);
        else {
            _saveBtn.IsEnabled = true;
            ApplyDiagnostic(err);
        }
    }
    public void SetTopLineForTest(int topLine) { _topLine = topLine; RenderViewport(); }
    public void SetLeftColForTest(int leftCol) { _leftCol = leftCol; RenderViewport(); }
    public bool FindNextForTest(string query) => FindNext(query);
    public bool VerifyCaretMovesForTest() {
        var (pf, pa) = (_editorFocused, _windowActive);
        (_editorFocused, _windowActive) = (true, true); UpdateCaretAndImeVisual();
        (_editorFocused, _windowActive) = (pf, pa); return _caretBar.Margin.Left > 0 || _caretBar.Margin.Top > 0;
    }
    public void InsertTextForTest(string text) => InsertText(text);
    public void SelectAllForTest() => SelectAll();
    public void DeleteSelectionForTest() => HandleBackspaceOrDelete(true);
    public void UndoForTest() => UndoOrRedo(false);
    public int MaxColsForTest => _maxCols;
    public Color EditorBgColorForTest => _editorBg.Color;
    public void ApplyThemeForTest(bool isDark) => ApplyEditorTheme(isDark);
    public void CloseForTest() => BeginClose(false, force: true);
    public string ReadNormalizedText() => string.Join('\n', _lines);
}
