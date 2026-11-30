using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Dart.Core.Models;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Dart.App.Helpers;

/// <summary>
/// Common contract implemented by every lazy-loaded Page hosted in MainWindow.ContentFrame.
/// </summary>
public interface IShellPage
{
    string TabKey { get; }
    Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null);
    bool FocusSearchBox();
    void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false) { }
}

public static class UiKit
{
    // Base brand hues (used for icon accents; text/badges use WCAG >= 4.5:1 theme-adapted shades below)
    public static readonly Color AccentBlue = Color.FromArgb(255, 0, 120, 212);
    public static readonly Color AccentTeal = Color.FromArgb(255, 13, 148, 136);
    public static readonly Color AccentIndigo = Color.FromArgb(255, 79, 70, 229);
    public static readonly Color StatusGreen = Color.FromArgb(255, 16, 137, 62);
    public static readonly Color StatusYellow = Color.FromArgb(255, 161, 98, 7);
    public static readonly Color MutedGray = Color.FromArgb(255, 100, 116, 139);

    // Live theme-synced brushes supporting Light, Dark, AND Contrast Themes (PDF pp. 51-57 & 65)
    private static readonly SolidColorBrush LiveLayerSurface = new(Color.FromArgb(140, 255, 255, 255));
    private static readonly SolidColorBrush LiveCardSurface = new(Color.FromArgb(200, 255, 255, 255));
    private static readonly SolidColorBrush LiveSubCardSurface = new(Color.FromArgb(150, 243, 245, 249));
    private static readonly SolidColorBrush LiveCardBorder = new(Color.FromArgb(22, 0, 0, 0));
    private static readonly SolidColorBrush LiveSubCardBorder = new(Color.FromArgb(16, 0, 0, 0));
    private static readonly SolidColorBrush LiveDividerBrush = new(Color.FromArgb(20, 0, 0, 0));
    private static readonly SolidColorBrush LivePrimaryText = new(Color.FromArgb(232, 0, 0, 0));
    private static readonly SolidColorBrush LiveSubtleText = new(Color.FromArgb(158, 0, 0, 0));
    private static readonly SolidColorBrush SelectedAccentBorder = new(Color.FromArgb(216, 0, 103, 192));
    private static readonly SolidColorBrush SelectedAccentSurface = new(Color.FromArgb(22, 0, 103, 192));

    // Cached static WinRT helpers, fonts & brushes (UI-thread affinity; eliminates thousands of COM allocations)
    private static readonly Lazy<UISettings?> SharedUiSettings = new(() => { try { return new UISettings(); } catch { return null; } });
    private static readonly Lazy<AccessibilitySettings?> SharedA11ySettings = new(() => { try { return new AccessibilitySettings(); } catch { return null; } });
    private static readonly Dictionary<Color, SolidColorBrush> CachedSolidBrushes = new(32);
    public static readonly FontFamily IconFontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    public static bool IsDarkTheme { get; private set; }
    public static bool IsHighContrast { get; private set; }
    public static ElementTheme CurrentElementTheme => IsDarkTheme ? ElementTheme.Dark : ElementTheme.Light;

    public static bool AreAnimationsEnabled()
    {
        try { return SharedUiSettings.Value?.AnimationsEnabled ?? true; }
        catch { return true; }
    }

    public static void SyncThemePalette(bool isDark)
    {
        var highContrast = false;
        UISettings? uiSettings = null;
        try
        {
            highContrast = SharedA11ySettings.Value?.HighContrast == true;
            if (highContrast)
                uiSettings = SharedUiSettings.Value;
        }
        catch { }

        IsHighContrast = highContrast;
        IsDarkTheme = isDark;

        if (highContrast && uiSettings != null)
        {
            // Contrast Themes (Aquatic, Desert, Dusk, Night sky) per PDF pp. 55-57
            var winBg = uiSettings.GetColorValue(UIColorType.Background);
            var winFg = uiSettings.GetColorValue(UIColorType.Foreground);
            var accent = uiSettings.GetColorValue(UIColorType.Accent);

            LiveLayerSurface.Color = winBg;
            LiveCardSurface.Color = winBg;
            LiveSubCardSurface.Color = winBg;
            LiveCardBorder.Color = winFg;
            LiveSubCardBorder.Color = winFg;
            LiveDividerBrush.Color = winFg;
            LivePrimaryText.Color = winFg;
            LiveSubtleText.Color = winFg;
            SelectedAccentBorder.Color = accent;
            SelectedAccentSurface.Color = Color.FromArgb(64, accent.R, accent.G, accent.B);
            return;
        }

        if (isDark)
        {
            LiveLayerSurface.Color = Color.FromArgb(90, 58, 58, 58);
            LiveCardSurface.Color = Color.FromArgb(150, 44, 46, 52);
            LiveSubCardSurface.Color = Color.FromArgb(120, 32, 34, 40);
            LiveCardBorder.Color = Color.FromArgb(30, 255, 255, 255);
            LiveSubCardBorder.Color = Color.FromArgb(22, 255, 255, 255);
            LiveDividerBrush.Color = Color.FromArgb(24, 255, 255, 255);
            LivePrimaryText.Color = Color.FromArgb(255, 255, 255, 255);
            LiveSubtleText.Color = Color.FromArgb(200, 205, 214, 226);
            SelectedAccentBorder.Color = Color.FromArgb(230, 96, 205, 255);
            SelectedAccentSurface.Color = Color.FromArgb(34, 96, 205, 255);
        }
        else
        {
            LiveLayerSurface.Color = Color.FromArgb(140, 255, 255, 255);
            LiveCardSurface.Color = Color.FromArgb(200, 255, 255, 255);
            LiveSubCardSurface.Color = Color.FromArgb(150, 243, 245, 249);
            LiveCardBorder.Color = Color.FromArgb(22, 0, 0, 0);
            LiveSubCardBorder.Color = Color.FromArgb(16, 0, 0, 0);
            LiveDividerBrush.Color = Color.FromArgb(20, 0, 0, 0);
            LivePrimaryText.Color = Color.FromArgb(232, 0, 0, 0);
            LiveSubtleText.Color = Color.FromArgb(158, 0, 0, 0);
            SelectedAccentBorder.Color = Color.FromArgb(216, 0, 103, 192);
            SelectedAccentSurface.Color = Color.FromArgb(22, 0, 103, 192);
        }
    }

    public static Style? TryGetStyle(string key) =>
        Application.Current?.Resources.TryGetValue(key, out var val) == true ? val as Style : null;

    public static Brush BrushOf(Color c)
    {
        if (CachedSolidBrushes.TryGetValue(c, out var existing))
            return existing;
        var brush = new SolidColorBrush(c);
        if (CachedSolidBrushes.Count < 128)
            CachedSolidBrushes[c] = brush;
        return brush;
    }
    public static Brush DividerBrush() => LiveDividerBrush;
    public static Brush SelectedBorderBrush() => SelectedAccentBorder;
    public static Brush SelectedSurfaceBrush() => SelectedAccentSurface;
    public static Brush PrimaryTextBrush() => LivePrimaryText;
    public static Brush SubtleTextBrush() => LiveSubtleText;

    // WCAG 2.0 G18 (>= 4.5:1 luminance contrast) semantic foreground colors per PDF p. 65
    public static Color AccessibleSuccessColor() =>
        IsHighContrast ? LivePrimaryText.Color :
        IsDarkTheme ? Color.FromArgb(255, 108, 203, 95) : Color.FromArgb(255, 14, 112, 14);

    public static Color AccessibleWarningColor() =>
        IsHighContrast ? LivePrimaryText.Color :
        IsDarkTheme ? Color.FromArgb(255, 250, 204, 21) : Color.FromArgb(255, 154, 93, 0);

    public static Color AccessibleDangerColor() =>
        IsHighContrast ? SelectedAccentBorder.Color :
        IsDarkTheme ? Color.FromArgb(255, 255, 153, 164) : Color.FromArgb(255, 196, 43, 28);

    public static Color AccessibleAccentColor() =>
        IsHighContrast ? SelectedAccentBorder.Color :
        IsDarkTheme ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 15, 108, 189);

    private static bool _nextPageEntranceArmed;

    public static void ArmNextPageEntrance(bool shouldAnimate)
    {
        _nextPageEntranceArmed = shouldAnimate;
    }

    /// <summary>
    /// Deterministic, GPU-accelerated Fluent bottom-to-top entrance animation driven directly by
    /// <see cref="Microsoft.UI.Composition"/> (<c>Visual.Translation</c> + <c>Visual.Opacity</c>).
    /// Runs after <c>Page.OnNavigatedTo</c> builds the page content so the animation clock starts on
    /// the compositor commit frame — eliminating intermittent missed animations caused by WinUI 3's
    /// <c>NavigationThemeTransition</c> on cached pages, rapid clicks, Back navigation, or slow layouts.
    /// </summary>
    public static void ApplyArmedPageEntrance(UIElement? target)
    {
        var shouldAnimate = _nextPageEntranceArmed;
        _nextPageEntranceArmed = false;
        if (target == null) return;

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(target, true);
            var visual = ElementCompositionPreview.GetElementVisual(target);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");

            if (!shouldAnimate || !AreAnimationsEnabled())
            {
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Opacity = 1f;
                return;
            }

            var compositor = visual.Compositor;
            // Windows 11 Fluent fast-out-slow-in deceleration curve
            var ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.10f, 0.90f),
                new Vector2(0.20f, 1.00f));

            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.InsertKeyFrame(0f, new Vector3(0f, 52f, 0f));
            slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            slideAnim.Duration = TimeSpan.FromMilliseconds(280);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.InsertKeyFrame(0f, 0f);
            fadeAnim.InsertKeyFrame(1f, 1f, ease);
            fadeAnim.Duration = TimeSpan.FromMilliseconds(180);

            visual.Properties.InsertVector3("Translation", new Vector3(0f, 52f, 0f));
            visual.Opacity = 0f;
            visual.StartAnimation("Translation", slideAnim);
            visual.StartAnimation("Opacity", fadeAnim);
        }
        catch
        {
            // Never allow composition helper issues to block page navigation
        }
    }

    public static NavigationTransitionInfo CreateNavigationTransition(bool drillIn = false)
    {
        if (!AreAnimationsEnabled())
            return new SuppressNavigationTransitionInfo();
        return drillIn
            ? new DrillInNavigationTransitionInfo()
            : new EntranceNavigationTransitionInfo();
    }

    public static TransitionCollection CreateRepositionTransitions()
    {
        if (!AreAnimationsEnabled())
            return [];
        return [new RepositionThemeTransition()];
    }

    public static SolidColorBrush CardSurfaceBrush() => LiveCardSurface;
    public static SolidColorBrush CardBorderBrush() => LiveCardBorder;

    public static ContentDialog CreateDialog(XamlRoot xamlRoot, string title) => new()
    {
        XamlRoot = xamlRoot,
        RequestedTheme = IsHighContrast ? ElementTheme.Default : CurrentElementTheme,
        Title = title
    };

    public static TextBlock MakeSectionHeader(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = LivePrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetHeadingLevel(tb, AutomationHeadingLevel.Level2);
        return tb;
    }

    /// <summary>
    /// Standard Windows 11 8px rounded surface card on a compact 4-epx spacing grid.
    /// </summary>
    public static Border MakePanel(UIElement child, Thickness? padding = null, double cornerRadius = 8)
    {
        return new Border
        {
            Background = LiveCardSurface,
            BorderBrush = LiveCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(cornerRadius),
            Padding = padding ?? new Thickness(12, 10, 12, 10),
            Child = child
        };
    }

    /// <summary>
    /// Container layer surface sitting directly on Mica (PDF p. 2798).
    /// </summary>
    public static Border MakeLayerContainer(UIElement child, Thickness? padding = null, double cornerRadius = 8)
    {
        return new Border
        {
            Background = LiveLayerSurface,
            BorderBrush = LiveCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(cornerRadius),
            Padding = padding ?? new Thickness(14, 10, 14, 10),
            Child = child
        };
    }

    public static Border MakeSubPanel(UIElement child, Thickness? padding = null, double cornerRadius = 6)
    {
        return new Border
        {
            Background = LiveSubCardSurface,
            BorderBrush = LiveSubCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(cornerRadius),
            Padding = padding ?? new Thickness(10, 6, 10, 6),
            Child = child
        };
    }

    /// <summary>
    /// Genuine WinUI 3 Button styled as an interactive Fluent action card (PDF p. 45 & p. 2858).
    /// </summary>
    public static Button MakeActionCardButton(
        string glyph,
        Color accent,
        TextBlock titleBlock,
        TextBlock descBlock,
        bool showChevron = false,
        ProgressRing? inlineSpinner = null)
    {
        var iconBox = MakeIconChip(glyph, accent, 32, 15, 6);
        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleBlock, descBlock }
        };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(iconBox);
        grid.Children.Add(textStack);

        if (inlineSpinner != null)
        {
            inlineSpinner.Width = 16;
            inlineSpinner.Height = 16;
            inlineSpinner.IsActive = false;
            inlineSpinner.Visibility = Visibility.Collapsed;
            inlineSpinner.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(inlineSpinner, 2);
            grid.Children.Add(inlineSpinner);
        }
        else if (showChevron)
        {
            var chevron = FluentIcon("\uE76C", 12);
            chevron.Foreground = LiveSubtleText;
            chevron.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(chevron, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            Grid.SetColumn(chevron, 2);
            grid.Children.Add(chevron);
        }

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8),
            Content = grid
        };
        AutomationProperties.SetLabeledBy(btn, titleBlock);
        if (!string.IsNullOrEmpty(descBlock.Text))
            AutomationProperties.SetHelpText(btn, descBlock.Text);
        return btn;
    }

    /// <summary>
    /// Compact Windows 11 SettingsCard row aligned cleanly with Expander cards (16px horizontal inset, LabeledBy accessibility wiring per PDF p. 7).
    /// </summary>
    public static Border MakeSettingsCard(
        string glyph,
        string title,
        string description,
        FrameworkElement rightControl,
        out TextBlock titleBlock,
        out TextBlock descBlock)
    {
        var inner = BuildSettingsHeaderGrid(glyph, title, description, rightControl, out titleBlock, out descBlock);
        return new Border
        {
            Background = LiveCardSurface,
            BorderBrush = LiveCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MinHeight = 56,
            Padding = new Thickness(16, 10, 16, 10),
            Child = inner
        };
    }

    /// <summary>
    /// Official Windows 11 Expander SettingsGroup (PDF pp. 3495-3500: Stretch alignment, unified padding with SettingsCards).
    /// </summary>
    public static Expander MakeSettingsExpander(
        string glyph,
        string title,
        string description,
        FrameworkElement? headerRightControl,
        UIElement expandedContent,
        out TextBlock titleBlock,
        out TextBlock descBlock,
        bool isExpanded = false)
    {
        var headerGrid = BuildSettingsHeaderGrid(glyph, title, description, headerRightControl, out titleBlock, out descBlock);
        headerGrid.MinHeight = 54;
        headerGrid.Padding = new Thickness(0, 10, 0, 10);

        var expander = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ExpandDirection = ExpandDirection.Down,
            IsExpanded = isExpanded,
            Padding = new Thickness(16, 10, 16, 10),
            CornerRadius = new CornerRadius(8),
            Header = headerGrid,
            Content = expandedContent
        };
        AutomationProperties.SetLabeledBy(expander, titleBlock);
        return expander;
    }

    public static Grid BuildSettingsHeaderGrid(
        string glyph,
        string title,
        string description,
        FrameworkElement? rightControl,
        out TextBlock titleBlock,
        out TextBlock descBlock)
    {
        if (rightControl is ToggleSwitch ts)
        {
            ts.OnContent = null;
            ts.OffContent = null;
            ts.MinWidth = 0;
            // Cancel ToggleSwitch's empty 12px On/OffContent spacer column and match 32px control height (6+20+6)
            ts.Margin = new Thickness(0, 0, -12, 0);
            ts.Resources["ToggleSwitchPreContentMargin"] = 6.0;
            ts.Resources["ToggleSwitchPostContentMargin"] = 6.0;
        }
        else if (rightControl is ComboBox cb)
        {
            // Normalize WinUI 3's asymmetric default ComboBoxPadding (12,5,0,7) so CJK text sits vertically centered
            cb.FontSize = 13;
            cb.Padding = new Thickness(11, 5, 8, 5);
            cb.VerticalContentAlignment = VerticalAlignment.Center;
        }

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = FluentIcon(glyph, 15);
        icon.Foreground = LivePrimaryText;
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Margin = new Thickness(2, 0, 0, 0);
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);

        titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            Foreground = LivePrimaryText,
            TextWrapping = TextWrapping.Wrap
        };
        descBlock = new TextBlock
        {
            Text = description,
            FontSize = 11.5,
            Foreground = LiveSubtleText,
            TextWrapping = TextWrapping.Wrap,
            Visibility = string.IsNullOrEmpty(description) ? Visibility.Collapsed : Visibility.Visible
        };

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleBlock, descBlock }
        };
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        if (rightControl != null)
        {
            rightControl.VerticalAlignment = VerticalAlignment.Center;
            // Wire UI Automation LabeledBy & HelpText per PDF p. 7 ("Labels and LabeledBy")
            if (rightControl is Control)
            {
                AutomationProperties.SetLabeledBy(rightControl, titleBlock);
                if (!string.IsNullOrEmpty(description))
                    AutomationProperties.SetHelpText(rightControl, description);
            }
            else if (rightControl is Panel panel && panel.Children.FirstOrDefault(c => c is Control) is Control firstCtrl)
            {
                AutomationProperties.SetLabeledBy(firstCtrl, titleBlock);
                if (!string.IsNullOrEmpty(description))
                    AutomationProperties.SetHelpText(firstCtrl, description);
            }

            Grid.SetColumn(rightControl, 2);
            grid.Children.Add(rightControl);
        }

        return grid;
    }

    public static Color AdaptIconAccentColor(Color baseColor, bool? darkOverride = null)
    {
        if (IsHighContrast) return LivePrimaryText.Color;
        var dark = darkOverride ?? IsDarkTheme;
        if (!dark) return baseColor;

        if (baseColor == AccentBlue) return Color.FromArgb(255, 96, 205, 255);
        if (baseColor == AccentTeal) return Color.FromArgb(255, 94, 234, 212);
        if (baseColor == AccentIndigo) return Color.FromArgb(255, 165, 180, 252);
        if (baseColor == StatusGreen) return Color.FromArgb(255, 108, 203, 95);
        if (baseColor == StatusYellow) return Color.FromArgb(255, 250, 204, 21);
        if (baseColor == MutedGray) return Color.FromArgb(255, 203, 213, 225);

        // Lighten any custom dark hue toward white for crisp dark-surface contrast
        var lum = 0.2126 * baseColor.R + 0.7152 * baseColor.G + 0.0722 * baseColor.B;
        if (lum < 150)
        {
            static byte Lift(byte c) => (byte)Math.Clamp((int)Math.Round(c + (255 - c) * 0.45), 0, 255);
            return Color.FromArgb(255, Lift(baseColor.R), Lift(baseColor.G), Lift(baseColor.B));
        }
        return baseColor;
    }

    public static Border MakeIconChip(string glyph, Color color, double boxSize = 36, double iconSize = 16, double radius = 8)
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = iconSize,
            FontFamily = IconFontFamily,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        var chip = new Border
        {
            Width = boxSize,
            Height = boxSize,
            CornerRadius = new CornerRadius(radius),
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon
        };

        void ApplyChipColors()
        {
            var dark = chip.ActualTheme == ElementTheme.Default
                ? IsDarkTheme
                : chip.ActualTheme == ElementTheme.Dark;
            var fg = AdaptIconAccentColor(color, dark);
            var bg = IsHighContrast
                ? LiveCardSurface.Color
                : Color.FromArgb(dark ? (byte)42 : (byte)26, fg.R, fg.G, fg.B);
            icon.Foreground = BrushOf(fg);
            chip.Background = BrushOf(bg);
            chip.BorderBrush = IsHighContrast ? LiveCardBorder : null;
            chip.BorderThickness = IsHighContrast ? new Thickness(1) : new Thickness(0);
        }

        ApplyChipColors();
        chip.ActualThemeChanged += (_, _) => ApplyChipColors();
        chip.Loaded += (_, _) => ApplyChipColors();
        return chip;
    }

    public static (Color Fg, Color Bg) GetBadgeColors(string status = "neutral")
    {
        var (fg, bg) = status switch
        {
            "pass" or "good" or "active" or "updated" or "bundled" =>
                (AccessibleSuccessColor(), IsDarkTheme ? Color.FromArgb(36, 108, 203, 95) : Color.FromArgb(24, 14, 112, 14)),
            "warn" or "mid" =>
                (AccessibleWarningColor(), IsDarkTheme ? Color.FromArgb(36, 250, 204, 21) : Color.FromArgb(26, 154, 93, 0)),
            "fail" or "bad" or "unavailable" or "missing" =>
                (AccessibleDangerColor(), IsDarkTheme ? Color.FromArgb(36, 255, 153, 164) : Color.FromArgb(24, 196, 43, 28)),
            "accent" =>
                (AccessibleAccentColor(), IsDarkTheme ? Color.FromArgb(36, 96, 205, 255) : Color.FromArgb(24, 15, 108, 189)),
            "teal" =>
                (IsDarkTheme ? Color.FromArgb(255, 94, 234, 212) : Color.FromArgb(255, 15, 118, 110),
                 IsDarkTheme ? Color.FromArgb(34, 94, 234, 212) : Color.FromArgb(24, 15, 118, 110)),
            "indigo" =>
                (IsDarkTheme ? Color.FromArgb(255, 165, 180, 252) : Color.FromArgb(255, 67, 56, 202),
                 IsDarkTheme ? Color.FromArgb(34, 165, 180, 252) : Color.FromArgb(24, 67, 56, 202)),
            _ =>
                (IsDarkTheme ? Color.FromArgb(255, 203, 213, 225) : Color.FromArgb(255, 71, 85, 105),
                 IsDarkTheme ? Color.FromArgb(32, 148, 163, 184) : Color.FromArgb(24, 100, 116, 139))
        };

        if (IsHighContrast)
        {
            fg = LivePrimaryText.Color;
            bg = LiveCardSurface.Color;
        }

        return (fg, bg);
    }

    public static void ApplyBadgeStyle(Border badge, TextBlock label, string text, string status = "neutral")
    {
        var (fg, bg) = GetBadgeColors(status);
        badge.Background = BrushOf(bg);
        badge.BorderBrush = IsHighContrast ? LiveCardBorder : null;
        badge.BorderThickness = IsHighContrast ? new Thickness(1) : new Thickness(0);
        label.Text = text;
        label.Foreground = BrushOf(fg);
    }

    public static Border MakeBadge(string text, string status = "neutral")
    {
        var (fg, bg) = GetBadgeColors(status);

        return new Border
        {
            Background = BrushOf(bg),
            BorderBrush = IsHighContrast ? LiveCardBorder : null,
            BorderThickness = IsHighContrast ? new Thickness(1) : new Thickness(0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(fg)
            }
        };
    }

    public static FontIcon FluentIcon(string glyph, double size = 16) => new()
    {
        Glyph = glyph,
        FontSize = size,
        FontFamily = IconFontFamily
    };

    public static string StripLeadingFlagRunes(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var sb = new StringBuilder(rawName.Length);
        var skippingLeading = true;
        foreach (var rune in rawName.EnumerateRunes())
        {
            if (skippingLeading)
            {
                if (rune.Value is (>= 0x1F1E6 and <= 0x1F1FF) or 0xFE0F or 0x200D || Rune.IsWhiteSpace(rune))
                    continue;
                skippingLeading = false;
            }
            sb.Append(rune.ToString());
        }
        var cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) ? rawName.Trim() : cleaned;
    }

    public static string CleanStrategyName(string? groupOrNodeName, string lang = "zh")
    {
        if (string.IsNullOrWhiteSpace(groupOrNodeName)) return "-";
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        if (groupOrNodeName == AppConstants.AutoGroup)
            return isEn ? "Auto (Lowest Latency)" : "Auto · 自动测速";
        if (groupOrNodeName == AppConstants.SmartGroup)
            return isEn ? "Smart (Adaptive)" : "Smart · 智能选路";
        if (groupOrNodeName == AppConstants.FallbackGroup)
            return isEn ? "Fallback (Failover)" : "Fallback · 故障转移";
        return StripLeadingFlagRunes(groupOrNodeName);
    }

    public static Border MakeHorizontalDivider() => new()
    {
        Height = 1,
        Background = LiveDividerBrush,
        Margin = new Thickness(0, 2, 0, 2)
    };

    /// <summary>
    /// Creates a compact 32-epx accessible AutoSuggestBox annotated with AutomationLandmarkType.Search
    /// per windows-apps-develop.pdf ("Landmarks and headings", pp. 10-11, and "Auto-suggest box", pp. 3591-3595),
    /// with vertically centered placeholder, text input, and query glyph.
    /// </summary>
    public static AutoSuggestBox CreateSearchBox(string placeholder, double width = double.NaN)
    {
        var box = new AutoSuggestBox
        {
            PlaceholderText = placeholder,
            QueryIcon = FluentIcon("\uE721", 13),
            Height = 32,
            MinHeight = 32,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        var templatePatched = false;
        box.Loaded += (s, _) =>
        {
            if (templatePatched || s is not AutoSuggestBox asb) return;
            asb.ApplyTemplate();
            if (FindDescendant<TextBox>(asb) is { } tb)
            {
                templatePatched = true;
                tb.Height = 32;
                tb.MinHeight = 32;
                tb.FontSize = 13;
                tb.Padding = new Thickness(10, 5, 6, 5);
                tb.VerticalContentAlignment = VerticalAlignment.Center;
                tb.ApplyTemplate();

                if (FindDescendantByName(tb, "PlaceholderTextContentPresenter") is FrameworkElement ph)
                {
                    ph.VerticalAlignment = VerticalAlignment.Center;
                    if (ph is TextBlock phTb)
                        phTb.Padding = new Thickness(10, 0, 6, 1);
                }
                if (FindDescendantByName(tb, "ContentElement") is ScrollViewer sv)
                {
                    sv.VerticalAlignment = VerticalAlignment.Center;
                    sv.Padding = new Thickness(10, 0, 6, 1);
                }
                if (FindDescendantByName(tb, "QueryButton") is Button qb)
                {
                    qb.Height = 30;
                    qb.MinHeight = 30;
                    qb.Padding = new Thickness(6, 0, 8, 0);
                    qb.VerticalAlignment = VerticalAlignment.Center;
                }
            }
        };

        AutomationProperties.SetLandmarkType(box, AutomationLandmarkType.Search);
        AutomationProperties.SetName(box, placeholder);
        AutomationProperties.SetAcceleratorKey(box, "Ctrl+F");
        ToolTipService.SetToolTip(box, $"{placeholder} (Ctrl+F)");

        if (!double.IsNaN(width))
            box.Width = width;
        else
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
        return box;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static DependencyObject? FindDescendantByName(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal))
                return fe;
            if (FindDescendantByName(child, name) is { } nested)
                return nested;
        }
        return null;
    }

    public static Color DelayColor(int? delayMs) => delayMs switch
    {
        null or <= 0 => AccessibleDangerColor(),
        < 200 => AccessibleSuccessColor(),
        < 500 => AccessibleWarningColor(),
        _ => AccessibleDangerColor()
    };

    /// <summary>
    /// Safely parses Unix timestamps from remote Subscription-Userinfo headers (handling both seconds and
    /// millisecond timestamps, while rejecting out-of-range unlimited sentinels without throwing).
    /// </summary>
    public static bool TryParseUnixTimestamp(long raw, out DateTimeOffset dto)
    {
        dto = default;
        if (raw <= 0) return false;
        var secs = raw >= 10_000_000_000L ? raw / 1000L : raw;
        if (secs < -62135596800L || secs > 253402300799L) return false;
        dto = DateTimeOffset.FromUnixTimeSeconds(secs);
        return true;
    }

    /// <summary>
    /// Native Shell COM <c>IFileSaveDialog</c> file save picker (modern Explorer UI, Per-Monitor V2 DPI,
    /// arbitrary path lengths, works identically in both standard AND elevated Admin/TUN sessions).
    /// </summary>
    public static Task<string?> PickSaveFileAsync(Window ownerWindow, string suggestedFileName, string ext, string desc)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(ownerWindow);
        var cleanExt = ext.TrimStart('.');
        var filters = new (string Name, string Spec)[]
        {
            ($"{desc} (*.{cleanExt})", $"*.{cleanExt}"),
            ("All Files (*.*)", "*.*")
        };
        return ShellFileDialogCom.PickFileAsync(isSave: true, hwnd, suggestedFileName, cleanExt, filters);
    }

    /// <summary>
    /// Native Shell COM <c>IFileOpenDialog</c> file open picker (modern Explorer UI, Per-Monitor V2 DPI,
    /// arbitrary path lengths, works identically in both standard AND elevated Admin/TUN sessions).
    /// </summary>
    public static Task<string?> PickOpenFileAsync(Window ownerWindow, params string[] extensions)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(ownerWindow);
        var patterns = extensions.Length > 0
            ? string.Join(';', extensions.Select(e => "*" + (e.StartsWith('.') ? e : "." + e)))
            : "*.*";
        var filters = new (string Name, string Spec)[]
        {
            ($"Supported Files ({patterns})", patterns),
            ("All Files (*.*)", "*.*")
        };
        return ShellFileDialogCom.PickFileAsync(
            isSave: false,
            hwnd,
            suggestedFileName: null,
            defaultExtension: extensions.FirstOrDefault()?.TrimStart('.'),
            filters);
    }
}
