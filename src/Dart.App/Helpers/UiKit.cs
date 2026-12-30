using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dart.App.Dialogs;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation.Collections;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using static System.Math;
using static Microsoft.UI.Xaml.Visibility;
using AP = Microsoft.UI.Xaml.Automation.AutomationProperties;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Helpers;

public interface IShellPage {
    string TabKey { get; }
    Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null);
    Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus, bool forceImmediate);
    bool FocusSearchBox();
    void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false);
}

public static class UiKit {
    public const int EntranceSettleWindowMs = 450;
    internal static Color ColorOf(uint a) => Color.FromArgb((byte)(a >> 24), (byte)(a >> 16), (byte)(a >> 8), (byte)a);

    public static readonly Color AccentBlue = ColorOf(0xFF0078D4);
    public static readonly Color AccentTeal = ColorOf(0xFF0D9488);
    public static readonly Color AccentIndigo = ColorOf(0xFF4F46E5);
    public static readonly Color StatusGreen = ColorOf(0xFF10893E);
    public static readonly Color StatusYellow = ColorOf(0xFFA16207);
    public static readonly Color MutedGray = ColorOf(0xFF64748B);
    // 0:Layer 1:Card 2:SubCard 3:CardBorder 4:SubBorder 5:Divider 6:Primary 7:Subtle 8:SelBorder 9:SelSurface
    private static readonly uint[] LightPal = [0x8CFFFFFF, 0xC8FFFFFF, 0x96F3F5F9, 0x16000000, 0x10000000,
        0x14000000, 0xE8000000, 0x9E000000, 0xD80067C0, 0x160067C0];
    private static readonly uint[] DarkPal = [0x5A3A3A3A, 0x962C2E34, 0x78202228, 0x1EFFFFFF, 0x16FFFFFF,
        0x18FFFFFF, 0xFFFFFFFF, 0xC8CDD6E2, 0xE660CDFF, 0x2260CDFF];
    private static readonly (Color L, uint D)[] DarkAccents = [(AccentBlue, 0xFF60CDFF), (AccentTeal, 0xFF5EEAD4),
        (AccentIndigo, 0xFFA5B4FC), (StatusGreen, 0xFF6CCB5F), (StatusYellow, 0xFFFACC15), (MutedGray, 0xFFCBD5E1)];
    internal static readonly SolidColorBrush[] Pal = Array.ConvertAll(LightPal, c => new SolidColorBrush(ColorOf(c)));
    private static readonly Lazy<UISettings?> UiSettingsRef = new(() => { try { return new(); } catch { return null; } });
    private static readonly Lazy<AccessibilitySettings?> A11yRef = new(() => { try { return new(); } catch { return null; } });
    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new(32);
    private sealed class RepeaterSyncState {
        public AotObservableCountVector? Vector;
        public readonly RealizedElementTracker<UIElement> Realized = new();
        public bool TracksRealized;
    }
    private static readonly ConditionalWeakTable<ItemsRepeater, RepeaterSyncState> RepeaterStates = [];
    private static readonly FontFamily FallbackIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static FontFamily? _iconFont;

    public static FontFamily IconFontFamily => _iconFont ??= Application.Current?.Resources
        .TryGetValue("SymbolThemeFontFamily", out var v) == true && v is FontFamily ff ? ff : FallbackIconFont;
    public static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    public static bool IsDarkTheme { get; private set; }
    public static bool IsHighContrast { get; private set; }
    internal static int ThemeKey => (IsDarkTheme ? 1 : 0) | (IsHighContrast ? 2 : 0);
    internal static Brush TransparentBrush => BrushOf(Microsoft.UI.Colors.Transparent);
    public static bool AreAnimationsEnabled() { try { return UiSettingsRef.Value?.AnimationsEnabled ?? true; } catch { return true; } }
    public static void SyncThemePalette(bool isDark) {
        var (hc, ui) = (false, (UISettings?)null);
        try { hc = A11yRef.Value?.HighContrast == true; if (hc) ui = UiSettingsRef.Value; } catch { }
        (IsHighContrast, IsDarkTheme) = (hc, isDark);
        if (hc && ui != null) {
            Color bg = ui.GetColorValue(UIColorType.Background), fg = ui.GetColorValue(UIColorType.Foreground);
            ReadOnlySpan<Color> c = [bg, bg, bg, fg, fg, fg, fg, fg, ui.GetColorValue(UIColorType.Accent), bg];
            for (var i = 0; i < Pal.Length; i++) Pal[i].Color = c[i];
            return;
        }
        for (var i = 0; i < Pal.Length; i++) Pal[i].Color = ColorOf((isDark ? DarkPal : LightPal)[i]);
    }
    public static void ApplyTitleBarButtonColors(AppWindow appWindow, bool isDark) {
        try {
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var tb = appWindow.TitleBar;
            tb.ButtonBackgroundColor = tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            if (IsHighContrast) {
                tb.ButtonForegroundColor = tb.ButtonInactiveForegroundColor = Pal[6].Color;
                tb.ButtonHoverForegroundColor = tb.ButtonHoverBackgroundColor =
                    tb.ButtonPressedForegroundColor = tb.ButtonPressedBackgroundColor = null;
                return;
            }
            tb.ButtonForegroundColor = ColorOf(isDark ? 0xFFF1F5F9u : 0xFF0F172Au);
            tb.ButtonInactiveForegroundColor = ColorOf(0xA094A3B8u);
            tb.ButtonHoverForegroundColor = tb.ButtonPressedForegroundColor =
                isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            tb.ButtonHoverBackgroundColor = ColorOf(isDark ? 0x1CFFFFFFu : 0x140F172Au);
            tb.ButtonPressedBackgroundColor = ColorOf(isDark ? 0x2CFFFFFFu : 0x240F172Au);
        } catch { }
    }
    public static Style? TryGetStyle(string key) =>
        Application.Current?.Resources.TryGetValue(key, out var v) == true ? v as Style : null;
    public static Brush BrushOf(Color c) =>
        BrushCache.TryGetValue(c, out var b) ? b : (BrushCache.Count < 128 ? BrushCache[c] = new(c) : new(c));
    public static Brush DividerBrush() => Pal[5];
    public static Brush SelectedBorderBrush() => Pal[8];
    public static Brush SelectedSurfaceBrush() => Pal[9];
    public static Brush PrimaryTextBrush() => Pal[6];
    public static Brush SubtleTextBrush() => Pal[7];
    private static Color AccColor(int hc, uint d, uint l) => IsHighContrast ? Pal[hc].Color : ColorOf(IsDarkTheme ? d : l);
    public static Color AccessibleSuccessColor() => AccColor(6, 0xFF6CCB5Fu, 0xFF0E700Eu);
    public static Color AccessibleWarningColor() => AccColor(6, 0xFFFACC15u, 0xFF925E00u);
    public static Color AccessibleDangerColor() => AccColor(8, 0xFFFF8A98u, 0xFFB91C30u);
    public static Color AccessibleAccentColor() => AccColor(8, 0xFF60CDFFu, 0xFF0F6CBDu);
    internal static GridLength Star(double v = 1) => new(v, GridUnitType.Star);
    public static (Frame HostFrame, Action<UIElement, int, bool> NavigateToPane) CreateSubTabFrame(
        UIElement initialPane, int initialIndex = 0) {
        var hosts = new Dictionary<UIElement, Page>();
        var (clip, prevIdx) = (new RectangleGeometry { Rect = new(0, -16, 4096, 16384) }, initialIndex);
        var frame = new Frame {
            IsNavigationStackEnabled = false, HorizontalAlignment = HAlign.Stretch,
            VerticalAlignment = VAlign.Top, Clip = clip, ContentTransitions = new() { new NavigationThemeTransition() }
        };
        void ClipTo(double w, double h, bool f) {
            var nh = Max(h + 64, 16384);
            if (w > 0 && (f || w > clip.Rect.Width + 0.5 || Abs(w - clip.Rect.Width) > 20 || nh > clip.Rect.Height))
                clip.Rect = new(0, -16, w, Max(clip.Rect.Height, nh));
        }
        frame.SizeChanged += (_, e) => ClipTo(e.NewSize.Width, e.NewSize.Height, false);
        frame.Navigated += (_, e) => {
            if (e.Content is not Page host || e.Parameter is not UIElement pane) return;
            (host.HorizontalAlignment, host.VerticalAlignment) = (HAlign.Stretch, VAlign.Top);
            if (hosts.TryGetValue(pane, out var prev) && !ReferenceEquals(prev, host)) prev.Content = null;
            if (VisualTreeHelper.GetParent(pane) is { } p && !ReferenceEquals(p, host)) {
                if (p is Page pg) pg.Content = null;
                else if (p is ContentControl cc) cc.Content = null;
                else if (p is ContentPresenter cp) cp.Content = null;
                else if (p is Border b) b.Child = null;
                else if (p is Panel pnl) pnl.Children.Remove(pane);
            }
            (hosts[pane], host.Content) = (host, pane);
        };
        frame.Navigate(typeof(Page), initialPane, new SuppressNavigationTransitionInfo());
        return (frame, (target, idx, suppress) => {
            if (idx == prevIdx && frame.Content is Page cur && ReferenceEquals(cur.Content, target)) return;
            var slide = !suppress && idx != prevIdx && AreAnimationsEnabled();
            if (slide) ClipTo(frame.ActualWidth, frame.ActualHeight, true);
            var eff = idx > prevIdx ? SlideNavigationTransitionEffect.FromRight : SlideNavigationTransitionEffect.FromLeft;
            prevIdx = idx;
            frame.Navigate(typeof(Page), target,
                slide ? new SlideNavigationTransitionInfo { Effect = eff } : new SuppressNavigationTransitionInfo());
        }
        );
    }
    public static void AttachHoverSpringScale(Control target, float hoverScale = 1.045f) {
        Microsoft.UI.Composition.SpringVector3NaturalMotionAnimation? anim = null; var hovered = false;
        void Anim(float s) {
            try {
                if (target.ActualWidth > 0 && target.ActualHeight > 0)
                    target.CenterPoint = new((float)(target.ActualWidth * 0.5), (float)(target.ActualHeight * 0.5), 0f);
                if (!AreAnimationsEnabled()) { target.Scale = System.Numerics.Vector3.One; return; }
                anim ??= CompositionTarget.GetCompositorForCurrentThread().CreateSpringVector3Animation();
                (anim.Target, anim.DampingRatio, anim.Period, anim.FinalValue) =
                    ("Scale", 0.65f, TimeSpan.FromMilliseconds(50), new(s, s, 1f));
                target.StartAnimation(anim);
            } catch { anim = null; }
        }
        void Ptr(RoutedEvent ev, Action fn) => target.AddHandler(ev, new PointerEventHandler((_, _) => fn()), true);
        PointerEventHandler leave = (_, _) => { hovered = false; Anim(1f); };
        target.PointerExited += leave; target.PointerCanceled += leave;
        target.PointerEntered += (_, _) => { hovered = true; if (target.IsEnabled) Anim(hoverScale); };
        Ptr(UIElement.PointerPressedEvent, () => { if (target.IsEnabled) Anim(0.975f); });
        Ptr(UIElement.PointerReleasedEvent, () => Anim(hovered && target.IsEnabled ? hoverScale : 1f));
        target.IsEnabledChanged += (_, _) => { if (!target.IsEnabled) Anim(1f); };
    }
    public static ContentDialog CreateDialog(XamlRoot root, string title) => new() {
        XamlRoot = root, Title = title,
        RequestedTheme = IsHighContrast ? ElementTheme.Default : (IsDarkTheme ? ElementTheme.Dark : ElementTheme.Light)
    };
    public static TextBlock MakeSectionHeader(string text) {
        var tb = Txt(text, 15, bold: true);
        AP.SetHeadingLevel(tb, AutomationHeadingLevel.Level2); return tb;
    }
    private static Border MakeSurface(int bg, int br, UIElement child, Thickness pad, double r) => new() {
        Background = Pal[bg], BorderBrush = Pal[br], BorderThickness = new(1), CornerRadius = new(r), Padding = pad, Child = child
    };
    public static Border MakePanel(UIElement child, Thickness? padding = null, double cornerRadius = 8, bool layer = false) =>
        MakeSurface(layer ? 0 : 1, 3, child, padding ?? (layer ? new(14, 10, 14, 10) : new(12, 10, 12, 10)), cornerRadius);
    public static Border MakeSubPanel(UIElement child, Thickness? padding = null, double cornerRadius = 6) =>
        MakeSurface(2, 4, child, padding ?? new(10, 6, 10, 6), cornerRadius);
    private static FontIcon RawIcon(string g, double sz, Brush? fg = null, HAlign? h = null) {
        var ic = Align(FluentIcon(g, sz), h, VAlign.Center);
        if (fg != null) ic.Foreground = fg;
        AP.SetAccessibilityView(ic, AccessibilityView.Raw); return ic;
    }
    public static Button MakeActionCardButton(string glyph, Color accent, TextBlock titleBlock, TextBlock descBlock,
        bool showChevron = false, ProgressRing? inlineSpinner = null) =>
        MakeActionCardButton(glyph, accent, titleBlock, descBlock, out _, showChevron, inlineSpinner);
    internal static Button MakeActionCardButton(string glyph, Color accent, TextBlock titleBlock, TextBlock descBlock,
        out UIElement? chevronElement, bool showChevron = false, ProgressRing? inlineSpinner = null) {
        var chevron = showChevron ? RawIcon("\uE76C", 12, Pal[7]) : null;
        chevronElement = chevron;
        FrameworkElement? trail = chevron != null && inlineSpinner != null
            ? new Grid { VerticalAlignment = VAlign.Center, Children = { chevron, inlineSpinner } }
            : (FrameworkElement?)inlineSpinner ?? chevron;
        var btn = new Button {
            HorizontalAlignment = HAlign.Stretch, HorizontalContentAlignment = HAlign.Stretch,
            VerticalContentAlignment = VAlign.Center, Padding = new(12, 8, 12, 8), CornerRadius = new(8),
            Content = Cols("Auto,1*,Auto", 10, MakeIconChip(glyph, accent, 32, 15, 6), VCenter(2, titleBlock, descBlock), trail)
        };
        AP.SetLabeledBy(btn, titleBlock); if (!string.IsNullOrEmpty(descBlock.Text)) AP.SetHelpText(btn, descBlock.Text);
        return btn;
    }
    public static Border MakeSettingsCard(string glyph, string title, string desc, FrameworkElement right,
        out TextBlock titleBlock, out TextBlock descBlock) =>
        MakeSettingsCard(glyph, title, desc, right, out _, out titleBlock, out descBlock);
    internal static Border MakeSettingsCard(string glyph, string title, string desc, FrameworkElement right,
        out FontIcon iconBlock, out TextBlock titleBlock, out TextBlock descBlock) {
        var c = MakePanel(BuildSettingsHeader(glyph, title, desc, right, out iconBlock, out titleBlock, out descBlock), new(16, 10, 16, 10));
        c.MinHeight = 56; return c;
    }
    internal static Grid BuildSettingsHeader(string glyph, string title, string desc, FrameworkElement? right,
        out TextBlock titleBlock, out TextBlock descBlock, bool policyStyle = false, Action? onToggle = null, Button? chevron = null) =>
        BuildSettingsHeader(glyph, title, desc, right, out _, out titleBlock, out descBlock, policyStyle, onToggle, chevron);
    internal static Grid BuildSettingsHeader(string glyph, string title, string desc, FrameworkElement? right,
        out FontIcon iconBlock, out TextBlock titleBlock, out TextBlock descBlock, bool policyStyle = false, Action? onToggle = null, Button? chevron = null) {
        var icon = iconBlock = RawIcon(glyph, 15, policyStyle ? Pal[7] : Pal[6]); icon.Margin = new(2, 0, 0, 0);
        titleBlock = Txt(title, policyStyle ? 14 : 13, semi: policyStyle, wrap: !policyStyle, ellipsis: policyStyle);
        descBlock = Txt(desc, policyStyle ? 12 : 11.5, subtle: true, wrap: !policyStyle, ellipsis: policyStyle);
        SetVis(descBlock, !string.IsNullOrEmpty(desc));
        FrameworkElement left = Cols("Auto,1*", 12, icon, VCenter(2, titleBlock, descBlock));
        if (right != null) {
            right.VerticalAlignment = VAlign.Center;
            var target = right as Control ?? (right as Panel)?.Children.OfType<Control>().FirstOrDefault(static c => c is not ProgressRing);
            if (target is ToggleSwitch ts) StyleToggle(ts, true);
            else if (target is ComboBox cb) (cb.FontSize, cb.Padding, cb.VerticalContentAlignment) = (13, new(11, 5, 8, 5), VAlign.Center);
            if (target is { } t) {
                AP.SetLabeledBy(t, titleBlock);
                if (!string.IsNullOrEmpty(desc)) AP.SetHelpText(t, desc);
            }
        }
        if (onToggle != null) {
            var btn = new Button {
                HorizontalAlignment = HAlign.Stretch, HorizontalContentAlignment = HAlign.Stretch,
                VerticalAlignment = VAlign.Center, Padding = new(0, 2, 4, 2), BorderThickness = new(0),
                Background = TransparentBrush, Content = left
            };
            btn.Click += (_, _) => onToggle(); AP.SetLabeledBy(btn, titleBlock);
            left = btn;
        }
        var g = chevron != null ? Cols("1*,Auto,30", 12, left, right, chevron) : Cols("1*,Auto", 12, left, right);
        g.ColumnDefinitions[0].MinWidth = 140; return g;
    }
    private static Color AdaptIconAccentColor(Color c, bool dark) {
        if (IsHighContrast) return Pal[6].Color; if (!dark) return c;
        foreach (var (l, d) in DarkAccents) if (c == l) return ColorOf(d);
        if (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B >= 150) return c;
        static byte Lift(byte v) => (byte)Clamp((int)Round(v + (255 - v) * 0.45), 0, 255);
        return Color.FromArgb(255, Lift(c.R), Lift(c.G), Lift(c.B));
    }
    private static void ApplyIconChipColors(Border chip) {
        if (chip.Tag is not Color color || chip.Child is not FontIcon icon) return;
        var dark = chip.ActualTheme == ElementTheme.Default ? IsDarkTheme : chip.ActualTheme == ElementTheme.Dark;
        var fg = AdaptIconAccentColor(color, dark);
        (icon.Foreground, chip.Background) = (BrushOf(fg),
            BrushOf(IsHighContrast ? Pal[1].Color : Color.FromArgb(dark ? (byte)42 : (byte)26, fg.R, fg.G, fg.B)));
        (chip.BorderBrush, chip.BorderThickness) = (IsHighContrast ? Pal[3] : null, new(IsHighContrast ? 1 : 0));
    }
    public static void UpdateIconChip(Border chip, string glyph, Color color) {
        if (chip.Child is FontIcon ic) ic.Glyph = glyph;
        chip.Tag = color; ApplyIconChipColors(chip);
    }
    public static Border MakeIconChip(string glyph, Color color, double boxSize = 36, double iconSize = 16, double radius = 8) {
        var chip = new Border {
            Width = boxSize, Height = boxSize, CornerRadius = new(radius), VerticalAlignment = VAlign.Center,
            Tag = color, Child = RawIcon(glyph, iconSize, h: HAlign.Center)
        };
        ApplyIconChipColors(chip); chip.ActualThemeChanged += (_, _) => ApplyIconChipColors(chip);
        chip.Loaded += (_, _) => ApplyIconChipColors(chip); return chip;
    }
    internal static (Color Fg, Color Bg) GetBadgeColors(string? status) {
        Color C(uint d, uint l) => ColorOf(IsDarkTheme ? d : l);
        return IsHighContrast ? (Pal[6].Color, Pal[1].Color) : status switch {
            "pass" or "excellent" or "active" or "updated" or "bundled" => (AccessibleSuccessColor(), C(0x246CCB5Fu, 0x180E700Eu)),
            "warn" or "fair" or "mid" => (AccessibleWarningColor(), C(0x24FACC15u, 0x20EAB308u)),
            "bad" => (C(0xFFFB923Cu, 0xFFC2410Cu), C(0x26FB923Cu, 0x1EF97316u)),
            "fail" or "poor" or "offline" or "unavailable" or "missing" => (AccessibleDangerColor(), C(0x26F43F5Eu, 0x1AE11D48u)),
            "accent" => (AccessibleAccentColor(), C(0x2460CDFFu, 0x180F6CBDu)),
            "teal" or "good" => (C(0xFF5EEAD4u, 0xFF0F766Eu), C(0x225EEAD4u, 0x180F766Eu)),
            "indigo" => (C(0xFFA5B4FCu, 0xFF4338CAu), C(0x22A5B4FCu, 0x184338CAu)),
            _ => (C(0xFFCBD5E1u, 0xFF475569u), C(0x2094A3B8u, 0x1864748Bu))
        };
    }
    internal static readonly (string Key, string Zh, string En)[] RuleTargetOptions =
        [("proxy", "代理", "Proxy"), ("direct", "直连", "Direct"), ("reject", "拒绝", "Reject")];
    internal static bool TryApplyMicaBackdrop(Window window, Action<Exception>? onError = null) {
        try {
            var useMica = MicaController.IsSupported()
                && Win32Native.GetSystemMetrics(Win32Native.SM_REMOTESESSION) == 0;
            if (useMica) {
                if (window.SystemBackdrop is not MicaBackdrop)
                    window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                return true;
            }
            if (window.SystemBackdrop != null) window.SystemBackdrop = null;
        } catch (Exception ex) {
            window.SystemBackdrop = null;
            onError?.Invoke(ex);
        }
        return false;
    }
    internal static void TryApplyWindowIcon(AppWindow? appWindow) {
        if (appWindow == null) return;
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
        if (File.Exists(ico)) appWindow.SetIcon(ico);
    }
    public static FrameworkElement MakeBadge(string text, string status = "neutral") => new BadgeSlot(text, status);
    public static FontIcon FluentIcon(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size, FontFamily = IconFontFamily };
    public static string StripLeadingFlagRunes(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var off = 0;
        while (off < raw.Length) {
            if (raw[off] == '\uD83C' && off + 1 < raw.Length && raw[off + 1] is >= '\uDDE6' and <= '\uDDFF') off += 2;
            else if (raw[off] is '\uFE0F' or '\u200D' || char.IsWhiteSpace(raw[off])) off++;
            else break;
        }
        var s = raw.AsSpan(off).Trim();
        return s.IsEmpty ? raw.Trim() : (off == 0 && s.Length == raw.Length ? raw : s.ToString());
    }
    public static string CleanStrategyName(string? name, string lang = "zh") {
        if (string.IsNullOrWhiteSpace(name)) return "-";
        var en = EqI(lang, "en");
        return name == AppConstants.AutoGroup ? (en ? "Auto (Lowest Latency)" : "Auto · 自动测速")
            : name == AppConstants.SmartGroup ? (en ? "Smart (Adaptive)" : "Smart · 智能选路")
            : name == AppConstants.FallbackGroup ? (en ? "Fallback (Failover)" : "Fallback · 故障转移")
            : StripLeadingFlagRunes(name);
    }
    public static AutoSuggestBox CreateSearchBox(string placeholder, double width = double.NaN) {
        static T? Find<T>(DependencyObject r, string? n = null) where T : DependencyObject {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(r); i++) {
                var c = VisualTreeHelper.GetChild(r, i);
                if (c is T t && (n == null || c is FrameworkElement fe && fe.Name == n)) return t;
                if (Find<T>(c, n) is { } sub) return sub;
            }
            return null;
        }
        var (box, patched) = (new AutoSuggestBox {
            QueryIcon = FluentIcon("\uE721", 13), Height = 32, MinHeight = 32,
            FontSize = 13, VerticalAlignment = VAlign.Center
        }, false);
        box.Loaded += (_, _) => {
            if (patched) return;
            box.ApplyTemplate(); if (Find<TextBox>(box) is not { } tb) return;
            patched = true;
            (tb.Height, tb.MinHeight, tb.FontSize, tb.Padding, tb.VerticalContentAlignment) = (32, 32, 13, new(10, 5, 6, 5), VAlign.Center);
            tb.ApplyTemplate();
            if (Find<FrameworkElement>(tb, "PlaceholderTextContentPresenter") is { } ph) {
                ph.VerticalAlignment = VAlign.Center; if (ph is TextBlock p) p.Padding = new(10, 0, 6, 1);
            }
            if (Find<ScrollViewer>(tb, "ContentElement") is { } sv) (sv.VerticalAlignment, sv.Padding) = (VAlign.Center, new(10, 0, 6, 1));
            if (Find<Button>(tb, "QueryButton") is { } qb)
                (qb.Height, qb.MinHeight, qb.Padding, qb.VerticalAlignment) = (30, 30, new(6, 0, 8, 0), VAlign.Center);
        };
        AP.SetLandmarkType(box, AutomationLandmarkType.Search); AP.SetAcceleratorKey(box, "Ctrl+F");
        SetSearchPlaceholder(box, placeholder);
        if (!double.IsNaN(width)) box.Width = width; else box.HorizontalAlignment = HAlign.Stretch;
        return box;
    }
    public static Color DelayColor(int? ms) => ms is > 0 and < 200 ? AccessibleSuccessColor()
        : ms is >= 200 and < 500 ? AccessibleWarningColor() : AccessibleDangerColor();
    internal static string DelayTone(int ms) => ms < 200 ? "pass" : ms < 500 ? "warn" : "fail";
    public static bool TryParseUnixTimestamp(long raw, out DateTimeOffset dto) {
        dto = default; var secs = raw >= 10_000_000_000L ? raw / 1000L : raw;
        if (raw <= 0 || secs is < -62135596800L or > 253402300799L) return false;
        dto = DateTimeOffset.FromUnixTimeSeconds(secs); return true;
    }
    internal static string FormatUnixLocal(long raw, string fmt = "yyyy-MM-dd HH:mm") =>
        raw > 0 && TryParseUnixTimestamp(raw, out var utc) ? utc.ToLocalTime().ToString(fmt) : "-";
    public static Task<string?> PickSaveFileAsync(Window owner, string name, string ext, string desc) {
        var c = ext.TrimStart('.');
        return ShellFileDialogCom.PickFileAsync(true, WinRT.Interop.WindowNative.GetWindowHandle(owner),
            name, c, new[] { ($"{desc} (*.{c})", $"*.{c}"), ("All Files (*.*)", "*.*") });
    }
    public static Task<string?> PickOpenFileAsync(Window owner, params string[] exts) {
        var pat = exts.Length > 0 ? string.Join(';', exts.Select(e => "*" + (e.StartsWith('.') ? e : "." + e))) : "*.*";
        return ShellFileDialogCom.PickFileAsync(false, WinRT.Interop.WindowNative.GetWindowHandle(owner),
            null, exts.FirstOrDefault()?.TrimStart('.'), new[] { ($"Supported Files ({pat})", pat), ("All Files (*.*)", "*.*") });
    }
    public static void SetSearchPlaceholder(AutoSuggestBox b, string ph) { b.PlaceholderText = ph; SetA11y(b, ph, $"{ph} (Ctrl+F)"); }
    internal static void SetPlaceholder(TextBox tb, string ph) { tb.PlaceholderText = ph; SetName(tb, ph); }
    public static void CopyText(string text) {
        try {
            var dp = new DataPackage(); dp.SetText(text);
            Clipboard.SetContent(dp);
        } catch { }
    }
    public static void CopyTextWithToast(string text, DartController ctrl, string msg) { CopyText(text); ctrl.RaiseToast(msg, false); }
    public static void CopyTextWithToast(string text, DartController ctrl, string en, string zh) =>
        CopyTextWithToast(text, ctrl, ctrl.Store.CurrentLanguage == "en" ? en : zh);
    internal static bool TryCopyNodeShareLink(ProxyNode node, DartController ctrl) {
        if (!ShareLinkParser.TryBuildShareLink(node, out var link)) return false;
        CopyTextWithToast(link, ctrl, "Copied share link to clipboard.", "已复制节点分享链接到剪贴板。"); return true;
    }
    public static Grid Cols(string spec, double spacing, params FrameworkElement?[] cells) => InitCols(new(), spec, spacing, cells);
    public static Grid HTrimRow(string spec, double spacing, params FrameworkElement?[] cells) =>
        Align(Cols(spec, spacing, cells), HAlign.Left);
    internal static void SetCols(Grid g, string spec, int rows = 0) {
        g.ColumnDefinitions.Clear(); g.RowDefinitions.Clear();
        foreach (var part in spec.Split(',')) {
            var p = part.AsSpan().Trim();
            GridLength gl = p.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? GridLength.Auto
                : p.EndsWith('*') ? Star(p.Length == 1 ? 1.0 : double.Parse(p[..^1], CultureInfo.InvariantCulture))
                : new(double.Parse(p, CultureInfo.InvariantCulture));
            g.ColumnDefinitions.Add(new() { Width = gl });
        }
        for (var r = 0; r < rows; r++) g.RowDefinitions.Add(new() { Height = GridLength.Auto });
    }
    public static Grid InitCols(Grid g, string spec, double spacing, params FrameworkElement?[] cells) {
        g.ColumnSpacing = spacing; SetCols(g, spec);
        for (var i = 0; i < cells.Length; i++) if (cells[i] is { } c) { Grid.SetColumn(c, i); g.Children.Add(c); }
        return g;
    }
    internal static void SetPos(FrameworkElement el, int r, int c, int span = 1) {
        Grid.SetRow(el, r); Grid.SetColumn(el, c);
        Grid.SetColumnSpan(el, span);
    }
    internal static void SetVis(UIElement el, bool vis) { var v = vis ? Visible : Collapsed; if (el.Visibility != v) el.Visibility = v; }
    internal static void SetVis(bool vis, params UIElement?[] els) { foreach (var el in els) if (el != null) SetVis(el, vis); }
    internal static T Id<T>(T el, string id) where T : DependencyObject { AP.SetAutomationId(el, id); return el; }
    internal static T Align<T>(T el, HAlign? h = null, VAlign? v = null) where T : FrameworkElement {
        if (h.HasValue) el.HorizontalAlignment = h.Value; if (v.HasValue) el.VerticalAlignment = v.Value;
        return el;
    }
    internal static void SetStyle(FrameworkElement el, Style? st) {
        if (st != null) { if (!ReferenceEquals(el.Style, st)) el.Style = st; } else if (el.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue)
            el.ClearValue(FrameworkElement.StyleProperty);
    }
    internal static void SetRingActive(ProgressRing r, bool active) { r.IsActive = active; SetVis(r, active); }
    internal static T AddTo<T>(T p, params UIElement?[] items) where T : Panel {
        foreach (var it in items) if (it != null) p.Children.Add(it); return p;
    }
    private static T CompactCtrl<T>(T c, Thickness? pad = null, double fontSize = 13) where T : Control {
        (c.Height, c.MinHeight, c.FontSize, c.CornerRadius, c.VerticalAlignment, c.VerticalContentAlignment) =
            (32, 32, fontSize, new(6), VAlign.Center, VAlign.Center);
        if (pad.HasValue) c.Padding = pad.Value; return c;
    }
    private static StackPanel MakeStack(Orientation o, double sp, VAlign va, UIElement?[] items) =>
        AddTo(new StackPanel { Orientation = o, Spacing = sp, VerticalAlignment = va }, items);
    public static StackPanel HStack(double sp, params UIElement?[] items) => MakeStack(Orientation.Horizontal, sp, VAlign.Center, items);
    public static StackPanel VStack(double sp, params UIElement?[] items) => MakeStack(Orientation.Vertical, sp, VAlign.Stretch, items);
    internal static StackPanel VCenter(double sp, params UIElement?[] items) => MakeStack(Orientation.Vertical, sp, VAlign.Center, items);
    internal static StackPanel VStackDivided(double sp, params UIElement[] items) {
        var p = new StackPanel { Spacing = sp };
        for (var i = 0; i < items.Length; i++) {
            if (i > 0) p.Children.Add(new Border { Height = 1, Background = Pal[5], Margin = new(0, 2, 0, 2) });
            p.Children.Add(items[i]);
        }
        return p;
    }
    public static TextBlock Txt(string text = "", double size = 12, bool subtle = false, bool bold = false,
        bool semi = false, bool mono = false, bool wrap = false, bool ellipsis = false) {
        var tb = new TextBlock { Text = text, FontSize = size, Foreground = subtle ? Pal[7] : Pal[6], VerticalAlignment = VAlign.Center };
        if (bold) tb.FontWeight = FontWeights.Bold; else if (semi) tb.FontWeight = FontWeights.SemiBold;
        if (mono) tb.FontFamily = MonoFontFamily; if (wrap) tb.TextWrapping = TextWrapping.Wrap;
        if (ellipsis) tb.TextTrimming = TextTrimming.CharacterEllipsis; return tb;
    }
    internal static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
    internal static bool EqI(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static void SetText(TextBlock tb, string text) { if (!Eq(tb.Text, text)) tb.Text = text; }
    internal static void SetName(DependencyObject el, string name) => AP.SetName(el, name);
    internal static void SetTip(DependencyObject el, string? tip) => ToolTipService.SetToolTip(el, tip);
    public static void SetA11y(DependencyObject el, string name, string? tip = null) { SetName(el, name); SetTip(el, tip ?? name); }
    internal static void SetA11yNameCached(DependencyObject el, string v, ref string c) { if (!Eq(c, v)) { c = v; SetName(el, v); } }
    internal static void AddHiddenAccelerator(UIElement el, VirtualKey key, VirtualKeyModifiers modifiers) {
        el.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        el.KeyboardAccelerators.Add(new() { Key = key, Modifiers = modifiers });
    }
    public static async Task RunSafeAsync(
        DartController ctrl, Func<Task> action, Control? busy = null, ProgressRing? ring = null, UIElement? hideIcon = null) {
        if (busy != null) busy.IsEnabled = false; if (hideIcon != null) hideIcon.Visibility = Collapsed;
        if (ring != null) SetRingActive(ring, true);
        try { await action(); } catch (OperationSupersededException) { } catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); } finally {
            if (ring != null) SetRingActive(ring, false);
            if (hideIcon != null) hideIcon.Visibility = Visible; if (busy != null) busy.IsEnabled = true;
        }
    }
    public static MenuFlyoutItem MakeMenuItem(string text, string? glyph, Action onClick, bool danger = false) {
        var it = new MenuFlyoutItem { Text = text, Icon = string.IsNullOrEmpty(glyph) ? null : FluentIcon(glyph, 14) };
        if (danger) it.Foreground = BrushOf(AccessibleDangerColor());
        it.Click += (_, _) => onClick(); return it;
    }
    public static MenuFlyoutItem MakeAsyncMenuItem(string text, string? glyph, DartController ctrl, Func<Task> fn, bool danger = false) =>
        MakeMenuItem(text, glyph, () => _ = RunSafeAsync(ctrl, fn), danger);
    internal static MenuFlyout MakeFlyout(FlyoutPlacementMode placement, params MenuFlyoutItemBase?[] items) {
        var f = new MenuFlyout { Placement = placement };
        foreach (var it in items) if (it != null) f.Items.Add(it); return f;
    }
    internal static InfoBar MakeInfoBar(InfoBarSeverity sev = InfoBarSeverity.Informational, bool open = false, bool closable = false) =>
        new() { Severity = sev, IsOpen = open, IsClosable = closable, Visibility = open ? Visible : Collapsed };
    internal static AppBarButton MakeAppBarBtn(IconElement icon, string? ak = null, bool vis = true, string? id = null) {
        var b = new AppBarButton { Icon = icon, Visibility = vis ? Visible : Collapsed, AccessKey = ak ?? "" };
        return id != null ? Id(b, id) : b;
    }
    internal static Button MakeBtn(
        string? content = null, double fontSize = 12.5, bool accent = false, double minWidth = 0, Thickness? padding = null) {
        var b = new Button { FontSize = fontSize, CornerRadius = new(6), VerticalAlignment = VAlign.Center };
        if (content != null) b.Content = content; if (minWidth > 0) b.MinWidth = minWidth;
        if (padding.HasValue) CompactCtrl(b, padding.Value, fontSize);
        if (accent && TryGetStyle("AccentButtonStyle") is { } st) b.Style = st;
        return b;
    }
    private static ToggleSwitch StyleToggle(ToggleSwitch sw, bool headerMargins = false) {
        (sw.OnContent, sw.OffContent, sw.MinWidth, sw.Margin, sw.VerticalAlignment) = (null, null, 0, new(0, 0, -12, 0), VAlign.Center);
        if (headerMargins) sw.Resources["ToggleSwitchPreContentMargin"] = sw.Resources["ToggleSwitchPostContentMargin"] = 6.0;
        return sw;
    }
    internal static ToggleSwitch MakeToggleSwitch(bool isOn = false, string? a11yName = null) {
        var sw = StyleToggle(new() { IsOn = isOn });
        if (a11yName != null) SetA11y(sw, a11yName); return sw;
    }
    internal static ToggleSwitch CreateGuardedToggle(bool isOn, string a11yName, HashSet<string> inFlight, string id,
        Func<bool?> readAuth, Func<bool, Task> onToggle, DartController ctrl, Action? onFinally = null, bool syncInFinally = false) =>
        CreateGuardedToggle(isOn, a11yName, inFlight, id, readAuth, onToggle, ctrl, out _, onFinally, syncInFinally);
    internal static ToggleSwitch CreateGuardedToggle(bool isOn, string a11yName, HashSet<string> inFlight, string id,
        Func<bool?> readAuth, Func<bool, Task> onToggle, DartController ctrl, out Action<bool> setOn,
        Action? onFinally = null, bool syncInFinally = false) {
        var (suppress, sw) = (false, MakeToggleSwitch(isOn, a11yName));
        void SetOn(bool v) {
            if (sw.IsOn == v) return;
            suppress = true;
            try { sw.IsOn = v; } finally { suppress = false; }
        }
        setOn = SetOn;
        sw.Toggled += async (_, _) => {
            if (suppress) return;
            var want = sw.IsOn;
            if (!inFlight.Add(id)) { SetOn(readAuth() ?? !want); return; }
            sw.IsEnabled = false;
            try { await onToggle(want); } catch (OperationSupersededException) { if (!syncInFinally && readAuth() is { } a) SetOn(a); } catch (Exception ex) { if (!syncInFinally) SetOn(readAuth() ?? !want); ctrl.RaiseToast(ex.Message, true); } finally {
                inFlight.Remove(id);
                if (syncInFinally && readAuth() is { } a) SetOn(a);
                sw.IsEnabled = true; onFinally?.Invoke();
            }
        };
        return sw;
    }
    internal static ProgressRing MakeProgressRing(double size = 14, bool active = false) =>
        new() { Width = size, Height = size, IsActive = active, Visibility = active ? Visible : Collapsed, VerticalAlignment = VAlign.Center };
    internal static (StackPanel Host, ProgressRing Ring) WrapBusyControl(Control control, double ringSize = 14, double spacing = 8) {
        var ring = MakeProgressRing(ringSize);
        return (HStack(spacing, ring, control), ring);
    }
    internal static async Task RunBusyControlAsync(Control control, ProgressRing ring, Func<Task> action, Func<bool>? computeEnabled = null) {
        control.IsEnabled = false;
        SetRingActive(ring, true);
        try { await action(); } finally {
            SetRingActive(ring, false);
            control.IsEnabled = computeEnabled?.Invoke() ?? true;
        }
    }
    private static readonly string[] EmptyPanelTags = [
        "__empty_0_0", "__empty_0_1", "__empty_0_2", "__empty_0_3",
        "__empty_1_0", "__empty_1_1", "__empty_1_2", "__empty_1_3"
    ];
    private static string EmptyPanelTag(bool center) => EmptyPanelTags[(center ? 4 : 0) | (ThemeKey & 3)];
    public static Border MakeEmptyPanel(string text, bool center = false) {
        var tb = Txt(text, 12.5, subtle: true, wrap: true);
        if (center) (tb.TextAlignment, tb.HorizontalAlignment) = (TextAlignment.Center, HAlign.Center);
        var panel = MakePanel(tb, new(center ? 16 : 12, center ? 22 : 12, center ? 16 : 12, center ? 22 : 12));
        panel.Tag = EmptyPanelTag(center);
        return panel;
    }
    public static void SetEmptyHostPanel(Border emptyHost, string text, bool center = false) {
        var wantTag = EmptyPanelTag(center);
        if (emptyHost.Child is Border { Child: TextBlock tb, Tag: string tag } && Eq(tag, wantTag)) SetText(tb, text);
        else emptyHost.Child = MakeEmptyPanel(text, center);
        SetVis(emptyHost, true);
    }
    public static UIElement MakeEmptyActionPanel(string? title, string sub, string btnText, Action onClick, bool framed = true) {
        var btn = MakeBtn(btnText, 14, accent: true, minWidth: 120); btn.Click += (_, _) => onClick();
        if (!framed) return VStack(6, Txt(sub, 12, subtle: true, wrap: true), btn);
        TextBlock t = Txt(title ?? "", 14, semi: true), s = Txt(sub, 12, subtle: true);
        t.HorizontalAlignment = s.HorizontalAlignment = btn.HorizontalAlignment = HAlign.Center;
        var st = Align(VStack(12, t, s, btn), HAlign.Center); st.Padding = new(24);
        return MakePanel(st);
    }
    internal static CardReconcileResult ReconcilePanelCards<TItem, TCard>(
        Panel host, KeyedCardReconciler<TCard> reconciler, IReadOnlyList<TItem> items,
        CardListRenderStamp stamp, string emptyText,
        Func<TItem, string> getId, Func<TItem, int> getFingerprint,
        Func<TItem, TCard> createCard, Func<TCard, UIElement> getVisual,
        Action<TCard, TItem> updateCard, bool centerEmpty = false) =>
        reconciler.Reconcile(
            items, stamp, getId, getFingerprint, createCard, updateCard,
            (idx, slot) => host.Children.Insert(idx, getVisual(slot)),
            idx => host.Children.RemoveAt(idx),
            (fromIdx, toIdx) => host.Children.Move((uint)fromIdx, (uint)toIdx),
            () => host.Children.Clear(),
            () => host.Children.Add(MakeEmptyPanel(emptyText, centerEmpty)),
            () => host.Children.Count);
    public static Task<bool> ConfirmDeleteAsync(XamlRoot root, bool isEn, string tEn, string tZh, string mEn, string mZh) =>
        AppDialogs.ShowDeleteConfirmDialogAsync(root, isEn ? tEn : tZh, isEn ? mEn : mZh,
            I18n.T("subs.delete", isEn ? "en" : "zh"), isEn ? "Cancel" : "取消");
    internal static Grid CreateStarGrid(int cols, int count, double gap) {
        cols = Max(1, cols);
        var g = new Grid { ColumnSpacing = gap, RowSpacing = gap };
        for (var c = 0; c < cols; c++) g.ColumnDefinitions.Add(new() { Width = Star() });
        for (var r = 0; r < (count + cols - 1) / cols; r++) g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        return g;
    }
    internal static Grid BuildActionCardGrid(DartController ctrl, int cols, Color accent, string lang,
        ReadOnlySpan<(string Glyph, string Key, string En, string Zh, Func<Task> Action)> cards, bool showBusy = true) {
        var g = CreateStarGrid(cols = Max(1, cols), cards.Length, 10);
        for (var i = 0; i < cards.Length; i++) {
            var c = cards[i];
            var ring = showBusy ? MakeProgressRing(14) : null;
            var btn = MakeActionCardButton(c.Glyph, accent, Txt(I18n.T(c.Key, lang), 13.5, bold: true),
                Txt(lang == "en" ? c.En : c.Zh, 11.5, subtle: true, wrap: true), out var chevron, showChevron: true, inlineSpinner: ring);
            btn.MinHeight = 72;
            btn.Click += (_, _) => _ = RunSafeAsync(ctrl, c.Action, showBusy ? btn : null, ring, ring != null ? chevron : null);
            SetPos(btn, i / cols, i % cols); g.Children.Add(btn);
        }
        return g;
    }
    public static (int? DaysLeft, long UsedBytes, long TotalBytes, Grid? QuotaTrack) BuildQuotaAndExpiryElements(
        SubscriptionUserInfo? info, string a11yName, double maxWidth = double.NaN) {
        int? days = info?.Expire is > 0 && TryParseUnixTimestamp(info.Expire.Value, out var utc)
            ? (int)Ceiling((utc.ToLocalTime() - DateTimeOffset.Now).TotalDays) : null;
        long used = (info?.Upload ?? 0) + (info?.Download ?? 0), total = info?.Total ?? 0;
        if (total <= 0) return (days, used, total, null);
        var (track, fill, rest, _) = CreateProportionalTrack(BrushOf(AccessibleAccentColor()), 5, 2.5);
        track.HorizontalAlignment = HAlign.Stretch; if (!double.IsNaN(maxWidth)) track.MaxWidth = maxWidth;
        SetProportionalTrack(fill, rest, Clamp((double)used / total, 0, 1)); SetName(track, a11yName);
        return (days, used, total, track);
    }
    private static (Grid Header, Action<double> ApplyWidth) CreateReflow(
        string spec, double colGap, double rowGap, double wrapBelow, FrameworkElement? spanLeft,
        double wrappedBottomPad, bool stretchWrappedRight, params FrameworkElement[] cells) {
        foreach (var c in cells) c.VerticalAlignment = VAlign.Center;
        var g = Cols(spec, colGap, cells); g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var (right, wrapped) = (cells[^1], false);
        return (g, w => {
            var wrap = w < wrapBelow;
            if (w <= 0 || wrap == wrapped) return;
            (wrapped, g.RowSpacing) = (wrap, wrap ? rowGap : 0);
            if (wrap) g.RowDefinitions.Add(new() { Height = GridLength.Auto });
            else if (g.RowDefinitions.Count > 1) g.RowDefinitions.RemoveAt(1);
            if (spanLeft != null) Grid.SetColumnSpan(spanLeft, wrap ? cells.Length : 1);
            SetPos(right, wrap ? 1 : 0, wrap ? 0 : cells.Length - 1, wrap ? cells.Length : 1);
            right.Margin = wrap && wrappedBottomPad > 0 ? new(0, 0, 0, wrappedBottomPad) : new(0);
            right.HorizontalAlignment = wrap ? (stretchWrappedRight ? HAlign.Stretch : HAlign.Left) : HAlign.Right;
        }
        );
    }
    public static (Grid Header, Action<double> ApplyWidth) CreateReflowCommandHeader(
        FrameworkElement leftTabs, FrameworkElement badge, FrameworkElement rightActions,
        double wrapBelow = 680, bool stretchWrappedRight = false) =>
        CreateReflow("Auto,1*,Auto", 8, 4, wrapBelow, null, 6, stretchWrappedRight, leftTabs, badge, rightActions);
    public static (Grid Header, Action<double> ApplyWidth) CreateReflowHeaderBar(
        FrameworkElement left, FrameworkElement right, double wrapBelow = 680, double colGap = 10,
        double rowGap = 8, double wrappedBottomPad = 0) =>
        CreateReflow("1*,Auto", colGap, rowGap, wrapBelow, left, wrappedBottomPad, false, left, right);
    public static (DropDownButton Button, Action<bool, string> Sync) CreateLocalizedRadioDropDown(string group,
        (string Key, string Zh, string En)[] opts, string initKey, Action<string> onSel, string? glyph = null, string? accessKey = null) {
        var (label, flyout) = (Txt(size: 12.5), new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        var items = Array.ConvertAll(opts, o => {
            var it = new RadioMenuFlyoutItem { GroupName = group, Tag = o.Key, IsChecked = o.Key == initKey };
            it.Click += (_, _) => onSel(o.Key); flyout.Items.Add(it);
            return it;
        });
        var btn = CompactCtrl(new DropDownButton {
            Flyout = flyout,
            Content = string.IsNullOrEmpty(glyph) ? (object)label : HStack(6, FluentIcon(glyph, 13), label)
        }, new(9, 0, 9, 0), 12.5);
        if (!string.IsNullOrEmpty(accessKey)) btn.AccessKey = accessKey;
        return (btn, (en, cur) => {
            for (var i = 0; i < opts.Length; i++) {
                items[i].Text = en ? opts[i].En : opts[i].Zh;
                if (items[i].IsChecked = opts[i].Key == cur) label.Text = items[i].Text;
            }
        }
        );
    }
    public static (Grid Container, TextBlock[] Labels, TextBlock[] Values, Action<double> ApplyWidth) CreateKpiStrip(
        int count, double wrapBelow = 660, UIElement[]? customVals = null, double valSize = 18, bool valSemi = false, string initVal = "") {
        var g = CreateStarGrid(count, count >= 4 ? count * 2 : count, 8); g.RowSpacing = 0;
        TextBlock[] labels = new TextBlock[count], values = new TextBlock[count]; var cards = new Border[count];
        for (var i = 0; i < count; i++) {
            (labels[i], values[i]) = (Txt(size: 11.5, subtle: true, ellipsis: true),
                Txt(initVal, valSize, bold: !valSemi, semi: valSemi, ellipsis: true));
            var ve = customVals != null && i < customVals.Length && customVals[i] != null ? customVals[i] : values[i];
            cards[i] = MakePanel(VStack(3, labels[i], ve), new(12, 8, 12, 8));
            SetPos(cards[i], 0, i); g.Children.Add(cards[i]);
        }
        var (wrap, cnt) = (false, count);
        return (g, labels, values, w => {
            var next = w < wrapBelow;
            if (w <= 0 || cnt < 4 || next == wrap) return;
            (wrap, g.RowSpacing) = (next, next ? 8 : 0);
            for (var i = 0; i < cnt; i++) SetPos(cards[i], next ? i / 2 : 0, next ? (i % 2) * 2 : i, next ? 2 : 1);
        }
        );
    }
    public static (SelectorBar Bar, SelectorBarItem[] Items, Action<string[]?, string?> Sync) CreateSelectorBar(
        (string Key, string? Glyph)[] specs, string initKey, Action<string, int> onSel, double fontSize = 14, Thickness? itemPadding = null) {
        var (bar, suppress) = (new SelectorBar { VerticalAlignment = VAlign.Center }, true);
        var items = Array.ConvertAll(specs, s => {
            var it = new SelectorBarItem { Tag = s.Key, FontSize = fontSize };
            if (!string.IsNullOrEmpty(s.Glyph)) it.Icon = FluentIcon(s.Glyph, 16);
            if (itemPadding.HasValue) it.Padding = itemPadding.Value;
            bar.Items.Add(it); return it;
        });
        bar.SelectedItem = Array.Find(items, it => it.Tag as string == initKey) ?? (items.Length > 0 ? items[0] : null);
        bar.SelectionChanged += (_, _) => {
            if (!suppress && bar.SelectedItem is SelectorBarItem { Tag: string k } sel) onSel(k, bar.Items.IndexOf(sel));
        };
        suppress = false;
        return (bar, items, (labels, selKey) => {
            suppress = true;
            try {
                if (labels != null) for (var i = 0; i < Min(items.Length, labels.Length); i++) items[i].Text = labels[i];
                if (selKey != null && Array.Find(items, it => it.Tag as string == selKey) is { } m) bar.SelectedItem = m;
            } finally { suppress = false; }
        }
        );
    }
    public static (ComboBox Combo, Action<bool, string?> Sync) CreateLocalizedComboBox(
        (string Key, string Zh, string En)[] opts, string initKey, Action<string> onSel, double width = 176) {
        var combo = CompactCtrl(new ComboBox());
        if (width > 0) combo.Width = width; else if (width < 0) combo.MinWidth = -width;
        var items = Array.ConvertAll(opts, o => {
            var it = new ComboBoxItem { Content = o.Zh, Tag = o.Key };
            combo.Items.Add(it); return it;
        });
        var (suppress, appliedEn) = (true, (bool?)null);
        int FindIdx(string k) => Max(0, Array.FindIndex(opts, o => EqI(o.Key, k)));
        combo.SelectedIndex = FindIdx(initKey);
        combo.SelectionChanged += (_, _) => { if (!suppress && combo.SelectedItem is ComboBoxItem { Tag: string k }) onSel(k); };
        suppress = false;
        return (combo, (en, selKey) => {
            suppress = true;
            try {
                if (appliedEn != en) {
                    appliedEn = en;
                    for (var i = 0; i < opts.Length; i++) items[i].Content = en ? opts[i].En : opts[i].Zh;
                }
                if (selKey != null && FindIdx(selKey) is var idx && combo.SelectedIndex != idx) combo.SelectedIndex = idx;
            } finally { suppress = false; }
        }
        );
    }
    public static Button CreateActionButton(string? glyph, string label, out TextBlock labelBlock, out ProgressRing? ring,
        out FontIcon? icon, bool withRing = false, bool accent = false, string? accessKey = null,
        bool bold = false, double fontSize = 12.5, Thickness? padding = null) {
        labelBlock = new() { Text = label, FontSize = fontSize, VerticalAlignment = VAlign.Center };
        if (bold) labelBlock.FontWeight = FontWeights.SemiBold; if (!accent) labelBlock.Foreground = Pal[6];
        ring = withRing ? MakeProgressRing(14) : null;
        icon = !string.IsNullOrEmpty(glyph) ? Align(FluentIcon(glyph, 13), v: VAlign.Center) : null;
        var btn = MakeBtn(accent: accent, padding: padding ?? new(10, 0, 10, 0));
        btn.Content = HStack(6, ring, icon, labelBlock); if (!string.IsNullOrEmpty(accessKey)) btn.AccessKey = accessKey;
        return btn;
    }
    public static T MakeCompactIconLabelButton<T>(string glyph, string? accessKey, out TextBlock label) where T : ContentControl, new() {
        label = new() { FontSize = 12.5, VerticalAlignment = VAlign.Center };
        var btn = CompactCtrl(new T { Content = HStack(5, Align(FluentIcon(glyph, 13), v: VAlign.Center), label) }, new(9, 0, 9, 0), 12.5);
        if (!string.IsNullOrEmpty(accessKey)) btn.AccessKey = accessKey; return btn;
    }
    public static Button MakeIconButton(string glyph, out FontIcon icon, double iconSize = 12, double boxSize = 32, bool transparent = false) {
        var btn = new Button {
            Width = boxSize, Height = boxSize, MinWidth = boxSize, MinHeight = boxSize, Padding = new(0),
            CornerRadius = new(6), VerticalAlignment = VAlign.Center, Content = icon = FluentIcon(glyph, iconSize)
        };
        if (transparent) (btn.BorderThickness, btn.Background) = (new(0), TransparentBrush); return btn;
    }
    public static TextBox CreateCompactTextBox(double minWidth = 0) {
        var tb = CompactCtrl(new TextBox(), new(10, 5, 10, 5));
        if (minWidth > 0) tb.MinWidth = minWidth; return tb;
    }
    public static CommandBar CreateCommandBar(params ICommandBarElement[] commands) {
        var bar = new CommandBar {
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, Background = TransparentBrush,
            OverflowButtonVisibility = CommandBarOverflowButtonVisibility.Auto, VerticalAlignment = VAlign.Center
        };
        foreach (var c in commands) bar.PrimaryCommands.Add(c); return bar;
    }
    public static Grid StyleCardPanel(Grid g, Thickness? padding = null, double cornerRadius = 6) {
        (g.Background, g.BorderBrush, g.BorderThickness, g.CornerRadius, g.Padding) =
            (Pal[1], Pal[3], new(1), new(cornerRadius), padding ?? new(10, 6, 10, 6));
        return g;
    }
    internal static (ItemsRepeater Repeater, PooledElementFactory Factory) CreatePooledRepeater<TRow>(
        Func<TRow> createRow, Action<TRow, int> bindRow, Action<TRow>? clearRow = null,
        double spacing = 4, int maxPool = 16) where TRow : UIElement {
        var factory = new PooledElementFactory(() => createRow(),
            clearRow != null ? el => { if (el is TRow r) clearRow(r); }
        : null, maxPool);
        var rep = new ItemsRepeater { Layout = new StackLayout { Spacing = spacing }, ItemTemplate = factory };
        var state = RepeaterStates.GetOrCreateValue(rep);
        state.TracksRealized = true;
        rep.ElementPrepared += (_, e) => {
            state.Realized.OnPrepared(e.Element, e.Index);
            if (e.Element is TRow r) bindRow(r, e.Index);
        };
        rep.ElementClearing += (_, e) => {
            state.Realized.OnClearing(e.Element);
            if (clearRow != null && e.Element is TRow r) clearRow(r);
        };
        rep.ElementIndexChanged += (_, e) => state.Realized.OnIndexChanged(e.Element, e.NewIndex);
        return (rep, factory);
    }
    public static void SyncRepeater(ItemsRepeater rep, int newCount, ref int lastCount, Action<UIElement, int> bind) {
        var state = RepeaterStates.GetOrCreateValue(rep);
        if (newCount <= 0) {
            lastCount = 0;
            state.Vector = null;
            state.Realized.Clear();
            rep.ItemsSource = null;
            return;
        }
        if (state.Vector == null || !ReferenceEquals(rep.ItemsSource, state.Vector)
            || Abs(newCount - state.Vector.Count) > 64) {
            state.Realized.Clear();
            state.Vector = new AotObservableCountVector(newCount);
            (lastCount, rep.ItemsSource) = (newCount, state.Vector);
            return;
        }
        lastCount = newCount;
        state.Vector.UpdateCount(newCount);
        if (state.TracksRealized) {
            state.Realized.BindRealizedInRange(newCount, bind);
            return;
        }
        for (var i = 0; i < newCount; i++) if (rep.TryGetElement(i) is { } el) bind(el, i);
    }
    public static void SyncRepeaterWithEmpty(ItemsRepeater rep, Border emptyHost, int count, ref int boundCount,
        double minHeight, string emptyMsg, Action<UIElement, int> bind) {
        if (count == 0) {
            if (RepeaterStates.TryGetValue(rep, out var state)) {
                state.Vector = null;
                state.Realized.Clear();
            }
            (boundCount, rep.ItemsSource, rep.MinHeight, rep.Visibility) = (0, null, 0, Collapsed);
            SetEmptyHostPanel(emptyHost, emptyMsg); return;
        }
        (emptyHost.Visibility, rep.MinHeight, rep.Visibility) = (Collapsed, minHeight, Visible);
        SyncRepeater(rep, count, ref boundCount, bind);
    }
    public static void ShowContextFlyoutAt(MenuFlyout flyout, UIElement target, ContextRequestedEventArgs args) {
        var opts = new FlyoutShowOptions();
        if (args.TryGetPosition(target, out var pt)) opts.Position = pt;
        flyout.ShowAt(target, opts); args.Handled = true;
    }
    public static void ReflowGrid(Grid g, bool compact, ReadOnlySpan<double> weights, ReadOnlySpan<FrameworkElement> items) {
        g.ColumnDefinitions.Clear(); g.RowDefinitions.Clear();
        if (compact) {
            g.ColumnDefinitions.Add(new() { Width = Star() });
            for (var i = 0; i < items.Length; i++) { g.RowDefinitions.Add(new() { Height = GridLength.Auto }); SetPos(items[i], i, 0); }
            return;
        }
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var i = 0; i < items.Length; i++) { g.ColumnDefinitions.Add(new() { Width = Star(weights[i]) }); SetPos(items[i], 0, i); }
    }
    public static void SetToolTipIfChanged(DependencyObject t, string? tip) {
        if (!Eq(ToolTipService.GetToolTip(t) as string, tip)) SetTip(t, tip);
    }
    public static async Task<string?> ReadClipboardTextAsync() {
        try { var pkg = Clipboard.GetContent(); if (pkg?.Contains(StandardDataFormats.Text) == true) return await pkg.GetTextAsync(); } catch { }
        return null;
    }
    public static void HandleImportDragOver(DragEventArgs e, string caption) {
        var ok = e.DataView.Contains(StandardDataFormats.StorageItems)
            || e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink);
        e.AcceptedOperation = ok ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (!ok) return;
        e.DragUIOverride.Caption = caption;
        e.DragUIOverride.IsCaptionVisible = e.DragUIOverride.IsGlyphVisible = true;
    }
    public static async Task<(List<string>? Paths, string? Text, bool BadStorage)> ExtractDropPayloadAsync(
        DragEventArgs e, Action<string>? onError = null) {
        var def = e.GetDeferral();
        (List<string>? paths, string? text, var badStorage) = (null, null, false);
        try {
            if (e.DataView.Contains(StandardDataFormats.StorageItems)) {
                paths = [.. (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>()
                    .Where(static f => f.Path.Length > 0).Select(static f => f.Path)];
                badStorage = paths.Count == 0;
            } else if (e.DataView.Contains(StandardDataFormats.WebLink)) text = (await e.DataView.GetWebLinkAsync())?.ToString();
            else if (e.DataView.Contains(StandardDataFormats.Text)) text = (await e.DataView.GetTextAsync())?.Trim();
        } catch (Exception ex) { onError?.Invoke(ex.Message); } finally { def.Complete(); }
        return (paths, text, badStorage);
    }
    public static void TryOpenShellTarget(string? pathOrUrl) {
        if (!FileUtils.TryNormalizeSafeOpenTarget(pathOrUrl, out var safe)) return;
        try {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(safe) {
                UseShellExecute = true, WorkingDirectory = FileUtils.ResolveSafeExternalWorkingDirectory(safe)
            });
        } catch { }
    }
    public static (Grid Track, ColumnDefinition FillCol, ColumnDefinition RestCol, Border FillBar) CreateProportionalTrack(
        Brush fillBrush, double height = 4, double cornerRadius = 2) {
        ColumnDefinition fill = new() { Width = Star(0) }, rest = new() { Width = Star() };
        Border bar = new() { Background = fillBrush, CornerRadius = new(cornerRadius) };
        return (new() {
            Height = height, CornerRadius = new(cornerRadius), Background = Pal[4],
            ColumnDefinitions = { fill, rest }, Children = { bar }
        }, fill, rest, bar);
    }
    public static void SetProportionalTrack(ColumnDefinition fill, ColumnDefinition rest, double ratio) {
        var c = Clamp(ratio, 0.0, 1.0); (fill.Width, rest.Width) = (Star(c), Star(Max(0.0001, 1.0 - c)));
    }
}

internal sealed partial class AotItemsVector(int count, IReadOnlyList<string>? strings) : IList<object>, IReadOnlyList<object>, IList {
    public static object? FromCount(int count) => count > 0 ? new AotItemsVector(count, null) : null;
    public static object? FromStrings(IReadOnlyList<string>? s) => s is { Count: > 0 } ? new AotItemsVector(s.Count, s) : null;
    public int Count => count;
    public object SyncRoot => this;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object this[int i] {
        get => (uint)i < (uint)count ? (strings != null ? strings[i] : i) : throw new ArgumentOutOfRangeException(nameof(i));
        set => throw Ro();
    }
    object? IList.this[int i] { get => this[i]; set => throw Ro(); }
    public int IndexOf(object? item) {
        if (strings == null) return item is int idx && (uint)idx < (uint)count ? idx : -1;
        if (item is not string target) return -1;
        for (var i = 0; i < strings.Count; i++) if (UiKit.Eq(strings[i], target)) return i;
        return -1;
    }
    private static NotSupportedException Ro() => new();
    public bool Contains(object? item) => IndexOf(item) >= 0;
    public void CopyTo(object[] a, int i) { ArgumentNullException.ThrowIfNull(a); for (var k = 0; k < count; k++) a[i + k] = this[k]; }
    public void CopyTo(Array a, int i) { ArgumentNullException.ThrowIfNull(a); for (var k = 0; k < count; k++) a.SetValue(this[k], i + k); }
    public IEnumerator<object> GetEnumerator() { for (var i = 0; i < count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(object item) => throw Ro();
    int IList.Add(object? value) => throw Ro();
    public void Clear() => throw Ro();
    public void RemoveAt(int index) => throw Ro();
    public void Insert(int i, object item) => throw Ro();
    void IList.Insert(int i, object? value) => throw Ro();
    public bool Remove(object item) => throw Ro();
    void IList.Remove(object? value) => throw Ro();
}

internal sealed partial class AotVectorChangedEventArgs(CollectionChange change, uint index) : IVectorChangedEventArgs {
    public CollectionChange CollectionChange => change;
    public uint Index => index;
}

internal sealed partial class AotObservableCountVector(int initialCount = 0)
    : IList<object>, IReadOnlyList<object>, IList, IObservableVector<object> {
    private int _count = Max(0, initialCount);
    public event VectorChangedEventHandler<object>? VectorChanged;
    public int Count => _count;
    public object SyncRoot => this;
    public bool IsReadOnly => true;
    public bool IsFixedSize => false;
    public bool IsSynchronized => false;
    public bool UpdateCount(int newCount) => CountVectorOps.ApplyTailDelta(ref _count, newCount,
        idx => VectorChanged?.Invoke(this, new AotVectorChangedEventArgs(CollectionChange.ItemInserted, (uint)idx)),
        idx => VectorChanged?.Invoke(this, new AotVectorChangedEventArgs(CollectionChange.ItemRemoved, (uint)idx)));
    public object this[int i] {
        get => (uint)i < (uint)_count ? CountVectorOps.BoxIndex(i) : throw new ArgumentOutOfRangeException(nameof(i));
        set => throw Ro();
    }
    object? IList.this[int i] { get => this[i]; set => throw Ro(); }
    public int IndexOf(object? item) => item is int idx && (uint)idx < (uint)_count ? idx : -1;
    private static NotSupportedException Ro() => new();
    public bool Contains(object? item) => IndexOf(item) >= 0;
    public void CopyTo(object[] a, int i) { ArgumentNullException.ThrowIfNull(a); for (var k = 0; k < _count; k++) a[i + k] = CountVectorOps.BoxIndex(k); }
    public void CopyTo(Array a, int i) { ArgumentNullException.ThrowIfNull(a); for (var k = 0; k < _count; k++) a.SetValue(CountVectorOps.BoxIndex(k), i + k); }
    public IEnumerator<object> GetEnumerator() { for (var i = 0; i < _count; i++) yield return CountVectorOps.BoxIndex(i); }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(object item) => throw Ro();
    int IList.Add(object? value) => throw Ro();
    public void Clear() => throw Ro();
    public void RemoveAt(int index) => throw Ro();
    public void Insert(int i, object item) => throw Ro();
    void IList.Insert(int i, object? value) => throw Ro();
    public bool Remove(object item) => throw Ro();
    void IList.Remove(object? value) => throw Ro();
}

internal sealed partial class BadgeSlot : Grid {
    private readonly TextBlock _label;
    private string? _text, _status;
    private int _themeKey = -1;
    public BadgeSlot(string text = "", string status = "neutral", double fontSize = 11, bool centerLabel = false) {
        (CornerRadius, Padding, VerticalAlignment) = (new(4), new(6, 1.5, 6, 1.5), VAlign.Center);
        _label = new() { FontSize = fontSize, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        if (centerLabel) _label.HorizontalAlignment = HAlign.Center; Children.Add(_label);
        if (!string.IsNullOrEmpty(text)) Set(text, status);
    }
    public void Set(string text, string status = "neutral") {
        var tk = UiKit.ThemeKey;
        if (tk == _themeKey && UiKit.Eq(_status, status) && UiKit.Eq(_text, text)) return;
        (_themeKey, _status, _text) = (tk, status, text);
        var (fg, bg) = UiKit.GetBadgeColors(status);
        (Background, BorderBrush, BorderThickness) =
            (UiKit.BrushOf(bg), UiKit.IsHighContrast ? UiKit.Pal[5] : null, new(UiKit.IsHighContrast ? 1 : 0));
        (_label.Text, _label.Foreground) = (text, UiKit.BrushOf(fg));
    }
    public void SetDelay(int? ms) { if (ms.HasValue) Set($"{ms.Value} ms", UiKit.DelayTone(ms.Value)); SetVisible(ms.HasValue); }
    public void SetVisible(bool visible) => UiKit.SetVis(this, visible);
}

internal sealed partial class PooledElementFactory(Func<UIElement> create, Action<UIElement>? onRecycle = null, int maxPool = 16)
    : IElementFactory {
    private readonly int _maxPool = Max(0, maxPool);
    private readonly Stack<UIElement> _pool = new();
    private readonly HashSet<UIElement> _pooledSet = new(ReferenceEqualityComparer.Instance);
    public int CreatedCount { get; private set; }
    public UIElement GetElement(ElementFactoryGetArgs args) {
        while (_pool.Count > 0) {
            var c = _pool.Pop(); _pooledSet.Remove(c);
            if (VisualTreeHelper.GetParent(c) is not { } p || ReferenceEquals(p, args.Parent)) return c;
        }
        CreatedCount++; return create();
    }
    public void RecycleElement(ElementFactoryRecycleArgs args) {
        if (args.Element is not { } el) return;
        onRecycle?.Invoke(el); if (_pool.Count < _maxPool && _pooledSet.Add(el)) _pool.Push(el);
    }
    public void TrimPool() { _pool.Clear(); _pooledSet.Clear(); }
}

public sealed partial class SettingsExpanderCard : Grid {
    private readonly Grid _header;
    private readonly Button? _headerToggleBtn, _chevronBtn;
    private readonly FontIcon? _chevronIcon;
    private readonly StackPanel? _bodyHost, _lazyBodyStack;
    private readonly Action<bool>? _onExpandedChanged;
    private Action<StackPanel>? _populateOnExpand;
    private bool _isExpanded, _canExpand;
    private void PopulateLazyIfNeeded() {
        if (_populateOnExpand is not { } pop || _lazyBodyStack == null) return;
        _populateOnExpand = null; pop(_lazyBodyStack);
    }
    private void ApplyHeaderInteractivity() {
        if (_headerToggleBtn != null) {
            _headerToggleBtn.IsHitTestVisible = _canExpand;
            _headerToggleBtn.IsTabStop = _canExpand;
            AP.SetAccessibilityView(_headerToggleBtn, _canExpand ? AccessibilityView.Control : AccessibilityView.Raw);
        }
        if (_chevronBtn == null) return;
        if (_canExpand) {
            if (_header.ColumnDefinitions.Count < 3) _header.ColumnDefinitions.Add(new() { Width = new(30) });
            Grid.SetColumn(_chevronBtn, 2);
            if (!_header.Children.Contains(_chevronBtn)) _header.Children.Add(_chevronBtn);
            UiKit.SetVis(_chevronBtn, true);
        } else {
            UiKit.SetVis(_chevronBtn, false);
            _header.Children.Remove(_chevronBtn);
            if (_header.ColumnDefinitions.Count > 2) _header.ColumnDefinitions.RemoveAt(2);
        }
    }
    public bool CanExpand {
        get => _canExpand;
        set {
            if (_bodyHost == null || _canExpand == value) return;
            _canExpand = value;
            if (!value && _isExpanded) {
                _isExpanded = false;
                UiKit.SetVis(_bodyHost, false);
                if (_chevronIcon != null) _chevronIcon.Glyph = "\uE70D";
            }
            ApplyHeaderInteractivity();
        }
    }
    public bool IsExpanded {
        get => _isExpanded;
        set {
            if (_bodyHost == null || (!_canExpand && value) || _isExpanded == value) return;
            _isExpanded = value; if (value) PopulateLazyIfNeeded();
            UiKit.SetVis(_bodyHost, value);
            if (_chevronIcon != null) _chevronIcon.Glyph = value ? "\uE70E" : "\uE70D";
            _onExpandedChanged?.Invoke(value);
        }
    }
    internal SettingsExpanderCard(string glyph, string title, string desc, FrameworkElement? right, UIElement? bodyContent,
        out TextBlock titleBlock, out TextBlock descBlock, bool isExpanded = false, bool canExpand = true,
        Action<StackPanel>? populateOnExpand = null, Thickness? headerPadding = null,
        Action<bool>? onExpandedChanged = null, bool policyStyle = false) {
        (Background, BorderBrush, BorderThickness, CornerRadius, HorizontalAlignment) =
            (UiKit.Pal[1], UiKit.Pal[3], new(1), new(8), HAlign.Stretch);
        var supportsExpand = canExpand || populateOnExpand != null || bodyContent != null;
        (_canExpand, _isExpanded, _populateOnExpand, _onExpandedChanged) =
            (supportsExpand && canExpand, supportsExpand && canExpand && isExpanded, populateOnExpand, onExpandedChanged);
        if (supportsExpand) {
            _chevronBtn = UiKit.MakeIconButton(_isExpanded ? "\uE70E" : "\uE70D", out _chevronIcon, 12, 30, true);
            _chevronIcon.Foreground = UiKit.Pal[7];
            _chevronBtn.Click += (_, _) => { if (_canExpand) IsExpanded = !IsExpanded; };
        }
        Action? onToggle = supportsExpand ? () => { if (_canExpand) IsExpanded = !IsExpanded; } : null;
        _header = UiKit.BuildSettingsHeader(glyph, title, desc, right, out titleBlock, out descBlock,
            policyStyle, onToggle, _canExpand ? _chevronBtn : null);
        _headerToggleBtn = supportsExpand ? _header.Children[0] as Button : null;
        if (_chevronBtn != null) AP.SetLabeledBy(_chevronBtn, titleBlock);
        ApplyHeaderInteractivity();
        (_header.MinHeight, _header.Padding) = (headerPadding.HasValue ? 36 : 56, headerPadding ?? new(16, 10, 12, 10));
        if (!supportsExpand) { Children.Add(_header); return; }
        UIElement body = populateOnExpand != null ? (_lazyBodyStack = new() { Spacing = 10 }) : (bodyContent ?? new Grid());
        if (_isExpanded) PopulateLazyIfNeeded();
        _bodyHost = new() {
            Visibility = _isExpanded ? Visible : Collapsed,
            Children = { new Border { Height = 1, Background = UiKit.Pal[5] }, new Border { Padding = new(16, 10, 16, 12), Child = body } }
        };
        Children.Add(UiKit.VStack(0, _header, _bodyHost));
    }
}

public sealed class SearchInputDebouncer {
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(SearchDebounceGate.DefaultDelayMs);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly SearchDebounceGate _gate;

    public SearchInputDebouncer(Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue, Action callback, TimeSpan? interval = null) {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentNullException.ThrowIfNull(callback);
        _timer = dispatcherQueue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = interval is { } iv && iv > TimeSpan.Zero ? iv : DefaultInterval;
        _gate = new SearchDebounceGate(callback, _timer.Start, _timer.Stop);
        _timer.Tick += (_, _) => _gate.OnTimerTick();
    }

    public bool IsPending => _gate.IsPending;
    public void Schedule() => _gate.Schedule();
    public void FlushNow() => _gate.FlushNow();
    public void Cancel() => _gate.Cancel();

    public void HandleTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !string.IsNullOrWhiteSpace(sender.Text))
            Schedule();
        else
            FlushNow();
    }
}
