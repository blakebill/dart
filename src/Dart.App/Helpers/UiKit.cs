using System.Globalization;
using System.Numerics;
using System.Text;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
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

    public static bool AreAnimationsEnabled()
    {
        try { return SharedUiSettings.Value?.AnimationsEnabled ?? true; }
        catch { return true; }
    }

    private static void SetPalette(Color layer, Color card, Color sub, Color cardBorder, Color subBorder,
        Color divider, Color primary, Color subtle, Color selBorder, Color selSurf)
    {
        LiveLayerSurface.Color = layer;
        LiveCardSurface.Color = card;
        LiveSubCardSurface.Color = sub;
        LiveCardBorder.Color = cardBorder;
        LiveSubCardBorder.Color = subBorder;
        LiveDividerBrush.Color = divider;
        LivePrimaryText.Color = primary;
        LiveSubtleText.Color = subtle;
        SelectedAccentBorder.Color = selBorder;
        SelectedAccentSurface.Color = selSurf;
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
            var winBg = uiSettings.GetColorValue(UIColorType.Background);
            var winFg = uiSettings.GetColorValue(UIColorType.Foreground);
            var accent = uiSettings.GetColorValue(UIColorType.Accent);
            SetPalette(winBg, winBg, winBg, winFg, winFg, winFg, winFg, winFg, accent, Color.FromArgb(64, accent.R, accent.G, accent.B));
            return;
        }

        if (isDark)
        {
            SetPalette(
                Color.FromArgb(90, 58, 58, 58), Color.FromArgb(150, 44, 46, 52), Color.FromArgb(120, 32, 34, 40),
                Color.FromArgb(30, 255, 255, 255), Color.FromArgb(22, 255, 255, 255), Color.FromArgb(24, 255, 255, 255),
                Color.FromArgb(255, 255, 255, 255), Color.FromArgb(200, 205, 214, 226),
                Color.FromArgb(230, 96, 205, 255), Color.FromArgb(34, 96, 205, 255));
        }
        else
        {
            SetPalette(
                Color.FromArgb(140, 255, 255, 255), Color.FromArgb(200, 255, 255, 255), Color.FromArgb(150, 243, 245, 249),
                Color.FromArgb(22, 0, 0, 0), Color.FromArgb(16, 0, 0, 0), Color.FromArgb(20, 0, 0, 0),
                Color.FromArgb(232, 0, 0, 0), Color.FromArgb(158, 0, 0, 0),
                Color.FromArgb(216, 0, 103, 192), Color.FromArgb(22, 0, 103, 192));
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
        IsDarkTheme ? Color.FromArgb(255, 250, 204, 21) : Color.FromArgb(255, 146, 94, 0);

    public static Color AccessibleDegradedColor() =>
        IsHighContrast ? LivePrimaryText.Color :
        IsDarkTheme ? Color.FromArgb(255, 251, 146, 60) : Color.FromArgb(255, 194, 65, 12);

    public static Color AccessibleDangerColor() =>
        IsHighContrast ? SelectedAccentBorder.Color :
        IsDarkTheme ? Color.FromArgb(255, 255, 138, 152) : Color.FromArgb(255, 185, 28, 48);

    public static Color AccessibleAccentColor() =>
        IsHighContrast ? SelectedAccentBorder.Color :
        IsDarkTheme ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 15, 108, 189);

    /// <summary>
    /// Creates an in-page <see cref="Frame"/> backed by WinUI 3's native <see cref="NavigationThemeTransition"/>
    /// and <see cref="SlideNavigationTransitionInfo"/> (<see cref="SlideNavigationTransitionEffect.FromRight"/> /
    /// <see cref="SlideNavigationTransitionEffect.FromLeft"/>) so <see cref="SelectorBar"/> sub-tab switches play
    /// the authentic outgoing-accelerate + incoming-decelerate transition.
    /// </summary>
    public static (Frame HostFrame, Action<UIElement, int, bool> NavigateToPane) CreateSubTabFrame(
        UIElement initialPane,
        int initialIndex = 0)
    {
        var hostByPane = new Dictionary<UIElement, Page>();
        var clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, -16, 4096, 16384) };
        var frame = new Frame
        {
            IsNavigationStackEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
            Clip = clip,
            ContentTransitions = [new NavigationThemeTransition()]
        };
        frame.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0)
                clip.Rect = new Windows.Foundation.Rect(0, -16, e.NewSize.Width, Math.Max(e.NewSize.Height + 64, 8192));
        };
        frame.Navigated += (_, e) =>
        {
            if (e.Content is not Page hostPage || e.Parameter is not UIElement pane)
                return;
            hostPage.HorizontalAlignment = HorizontalAlignment.Stretch;
            hostPage.VerticalAlignment = VerticalAlignment.Top;
            if (hostByPane.TryGetValue(pane, out var prevHost) && !ReferenceEquals(prevHost, hostPage))
                prevHost.Content = null;
            hostByPane[pane] = hostPage;
            hostPage.Content = pane;
        };

        var previousSelectedIndex = initialIndex;
        frame.Navigate(typeof(Page), initialPane, new SuppressNavigationTransitionInfo());

        void NavigateToPane(UIElement targetPane, int currentSelectedIndex, bool suppressAnimation)
        {
            if (currentSelectedIndex == previousSelectedIndex &&
                frame.Content is Page curPage &&
                ReferenceEquals(curPage.Content, targetPane))
            {
                return;
            }

            NavigationTransitionInfo transitionInfo;
            if (suppressAnimation || currentSelectedIndex == previousSelectedIndex || !AreAnimationsEnabled())
            {
                transitionInfo = new SuppressNavigationTransitionInfo();
            }
            else
            {
                var slideNavigationTransitionEffect = currentSelectedIndex - previousSelectedIndex > 0
                    ? SlideNavigationTransitionEffect.FromRight
                    : SlideNavigationTransitionEffect.FromLeft;
                transitionInfo = new SlideNavigationTransitionInfo { Effect = slideNavigationTransitionEffect };
            }

            previousSelectedIndex = currentSelectedIndex;
            frame.Navigate(typeof(Page), targetPane, transitionInfo);
        }

        return (frame, NavigateToPane);
    }

    /// <summary>
    /// Attaches a subtle WinUI 3 Animation Interop <see cref="Microsoft.UI.Composition.SpringVector3NaturalMotionAnimation"/>
    /// (<c>Target = "Scale"</c>, <see cref="UIElement.StartAnimation"/>) centered on the control.
    /// </summary>
    public static void AttachHoverSpringScale(Control target, float hoverScale = 1.045f)
    {
        Microsoft.UI.Composition.SpringVector3NaturalMotionAnimation? springAnim = null;
        var isHovered = false;

        void SyncCenter()
        {
            if (target.ActualWidth > 0 && target.ActualHeight > 0)
                target.CenterPoint = new Vector3((float)(target.ActualWidth * 0.5), (float)(target.ActualHeight * 0.5), 0f);
        }

        void AnimateScale(float scale)
        {
            try
            {
                SyncCenter();
                if (!AreAnimationsEnabled())
                {
                    target.Scale = Vector3.One;
                    return;
                }
                if (springAnim == null)
                {
                    var compositor = Microsoft.UI.Xaml.Media.CompositionTarget.GetCompositorForCurrentThread();
                    springAnim = compositor.CreateSpringVector3Animation();
                    springAnim.Target = "Scale";
                    springAnim.DampingRatio = 0.65f;
                    springAnim.Period = TimeSpan.FromMilliseconds(50);
                }
                springAnim.FinalValue = new Vector3(scale, scale, 1f);
                target.StartAnimation(springAnim);
            }
            catch
            {
                // Never allow composition interop issues to disrupt button interaction
            }
        }

        target.SizeChanged += (_, _) => SyncCenter();
        target.PointerEntered += (_, _) =>
        {
            isHovered = true;
            if (target.IsEnabled)
                AnimateScale(hoverScale);
        };
        target.PointerExited += (_, _) =>
        {
            isHovered = false;
            AnimateScale(1f);
        };
        target.PointerCanceled += (_, _) =>
        {
            isHovered = false;
            AnimateScale(1f);
        };
        target.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
        {
            if (target.IsEnabled)
                AnimateScale(0.975f);
        }), handledEventsToo: true);
        target.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
        {
            AnimateScale(isHovered && target.IsEnabled ? hoverScale : 1f);
        }), handledEventsToo: true);
        target.IsEnabledChanged += (_, _) =>
        {
            if (!target.IsEnabled)
                AnimateScale(1f);
        };
    }

    public static TransitionCollection CreateRepositionTransitions() =>
        AreAnimationsEnabled() ? [new RepositionThemeTransition()] : [];

    public static SolidColorBrush CardSurfaceBrush() => LiveCardSurface;
    public static SolidColorBrush CardBorderBrush() => LiveCardBorder;

    public static ContentDialog CreateDialog(XamlRoot xamlRoot, string title) => new()
    {
        XamlRoot = xamlRoot,
        RequestedTheme = IsHighContrast ? ElementTheme.Default : (IsDarkTheme ? ElementTheme.Dark : ElementTheme.Light),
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

    private static void ApplyIconChipColors(Border chip)
    {
        if (chip.Tag is not Color color || chip.Child is not FontIcon icon) return;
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

    private static void OnIconChipThemeChanged(FrameworkElement sender, object args)
    {
        if (sender is Border chip) ApplyIconChipColors(chip);
    }

    private static void OnIconChipLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border chip) ApplyIconChipColors(chip);
    }

    public static void UpdateIconChip(Border chip, string glyph, Color color)
    {
        if (chip.Child is FontIcon icon)
            icon.Glyph = glyph;
        chip.Tag = color;
        ApplyIconChipColors(chip);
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
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);

        var chip = new Border
        {
            Width = boxSize,
            Height = boxSize,
            CornerRadius = new CornerRadius(radius),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = color,
            Child = icon
        };

        ApplyIconChipColors(chip);
        chip.ActualThemeChanged += OnIconChipThemeChanged;
        chip.Loaded += OnIconChipLoaded;
        return chip;
    }

    public static (Color Fg, Color Bg) GetBadgeColors(string status = "neutral")
    {
        var (fg, bg) = status switch
        {
            "pass" or "good" or "active" or "updated" or "bundled" =>
                (AccessibleSuccessColor(), IsDarkTheme ? Color.FromArgb(36, 108, 203, 95) : Color.FromArgb(24, 14, 112, 14)),
            "warn" or "mid" =>
                (AccessibleWarningColor(), IsDarkTheme ? Color.FromArgb(36, 250, 204, 21) : Color.FromArgb(32, 234, 179, 8)),
            "bad" =>
                (AccessibleDegradedColor(), IsDarkTheme ? Color.FromArgb(38, 251, 146, 60) : Color.FromArgb(30, 249, 115, 22)),
            "fail" or "unavailable" or "missing" =>
                (AccessibleDangerColor(), IsDarkTheme ? Color.FromArgb(38, 244, 63, 94) : Color.FromArgb(26, 225, 29, 72)),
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
        var label = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label
        };
        ApplyBadgeStyle(badge, label, text, status);
        return badge;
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
        var offset = 0;
        foreach (var rune in rawName.EnumerateRunes())
        {
            if (rune.Value is (>= 0x1F1E6 and <= 0x1F1FF) or 0xFE0F or 0x200D || Rune.IsWhiteSpace(rune))
            {
                offset += rune.Utf16SequenceLength;
                continue;
            }
            break;
        }
        var trimmed = rawName.AsSpan(offset).Trim();
        return trimmed.IsEmpty ? rawName.Trim() : (offset == 0 && trimmed.Length == rawName.Length ? rawName : trimmed.ToString());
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
            if (FindDescendant(asb, static c => c is TextBox) is TextBox tb)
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

    private static DependencyObject? FindDescendantByName(DependencyObject root, string name) =>
        FindDescendant(root, c => c is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal));

    private static DependencyObject? FindDescendant(DependencyObject root, Func<DependencyObject, bool> predicate)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (predicate(child)) return child;
            if (FindDescendant(child, predicate) is { } nested) return nested;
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

    public static void SetSearchPlaceholder(AutoSuggestBox box, string placeholder)
    {
        box.PlaceholderText = placeholder;
        AutomationProperties.SetName(box, placeholder);
        ToolTipService.SetToolTip(box, $"{placeholder} (Ctrl+F)");
    }

    public static void CopyText(string text)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
        }
        catch { }
    }

    public static void CopyTextWithToast(string text, DartController ctrl, string message)
    {
        CopyText(text);
        ctrl.RaiseToast(message, false);
    }

    public static void CopyTextWithToast(string text, DartController ctrl, string toastEn, string toastZh) =>
        CopyTextWithToast(text, ctrl, ctrl.Store.CurrentLanguage == "en" ? toastEn : toastZh);

    public static Grid Cols(string spec, double spacing, params FrameworkElement?[] cells)
    {
        var g = new Grid { ColumnSpacing = spacing };
        var parts = spec.Split(',');
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i].AsSpan().Trim();
            GridLength gl;
            if (p.Equals("Auto", StringComparison.OrdinalIgnoreCase))
                gl = GridLength.Auto;
            else if (p.EndsWith('*'))
                gl = new GridLength(p.Length == 1 ? 1.0 : double.Parse(p[..^1], CultureInfo.InvariantCulture), GridUnitType.Star);
            else
                gl = new GridLength(double.Parse(p, CultureInfo.InvariantCulture));
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = gl });
        }
        for (var i = 0; i < cells.Length; i++)
        {
            if (cells[i] is { } c)
            {
                Grid.SetColumn(c, i);
                g.Children.Add(c);
            }
        }
        return g;
    }

    public static StackPanel HStack(double spacing, params UIElement[] items)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in items) sp.Children.Add(item);
        return sp;
    }

    public static StackPanel VStack(double spacing, params UIElement[] items)
    {
        var sp = new StackPanel { Spacing = spacing };
        foreach (var item in items) sp.Children.Add(item);
        return sp;
    }

    public static TextBlock Txt(string text = "", double size = 12, bool subtle = false, bool bold = false,
        bool semi = false, bool mono = false, bool wrap = false, bool ellipsis = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = subtle ? LiveSubtleText : LivePrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (bold) tb.FontWeight = FontWeights.Bold;
        else if (semi) tb.FontWeight = FontWeights.SemiBold;
        if (mono) tb.FontFamily = MonoFontFamily;
        if (wrap) tb.TextWrapping = TextWrapping.Wrap;
        if (ellipsis) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        return tb;
    }

    public static void SetA11y(DependencyObject el, string name, string? tip = null)
    {
        AutomationProperties.SetName(el, name);
        ToolTipService.SetToolTip(el, tip ?? name);
    }

    public static async Task RunSafeAsync(DartController ctrl, Func<Task> action, Control? busyCtrl = null,
        ProgressRing? ring = null, UIElement? hideIcon = null)
    {
        if (busyCtrl != null) busyCtrl.IsEnabled = false;
        if (hideIcon != null) hideIcon.Visibility = Visibility.Collapsed;
        if (ring != null) { ring.Visibility = Visibility.Visible; ring.IsActive = true; }
        try
        {
            await action();
        }
        catch (OperationSupersededException) { }
        catch (Exception ex) { ctrl.RaiseToast(ex.Message, true); }
        finally
        {
            if (ring != null) { ring.IsActive = false; ring.Visibility = Visibility.Collapsed; }
            if (hideIcon != null) hideIcon.Visibility = Visibility.Visible;
            if (busyCtrl != null) busyCtrl.IsEnabled = true;
        }
    }

    public static MenuFlyoutItem MakeMenuItem(string text, string? glyph, Action onClick, bool danger = false)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (!string.IsNullOrEmpty(glyph)) item.Icon = FluentIcon(glyph, 14);
        if (danger) item.Foreground = BrushOf(AccessibleDangerColor());
        item.Click += (_, _) => onClick();
        return item;
    }

    public static Border MakeEmptyPanel(string text, bool center = false)
    {
        var tb = Txt(text, size: 12.5, subtle: true, wrap: true);
        if (center)
        {
            tb.TextAlignment = TextAlignment.Center;
            tb.HorizontalAlignment = HorizontalAlignment.Center;
        }
        return MakePanel(tb, new Thickness(center ? 16 : 12, center ? 22 : 12, center ? 16 : 12, center ? 22 : 12));
    }

    public static (Grid Header, Action<double> ApplyWidth) CreateReflowCommandHeader(
        FrameworkElement leftTabs,
        FrameworkElement badge,
        FrameworkElement rightActions,
        double wrapBelowWidth = 680)
    {
        leftTabs.VerticalAlignment = VerticalAlignment.Center;
        badge.VerticalAlignment = VerticalAlignment.Center;
        rightActions.VerticalAlignment = VerticalAlignment.Center;

        var g = new Grid { ColumnSpacing = 8, RowSpacing = 0 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(leftTabs, 0); Grid.SetColumn(leftTabs, 0);
        Grid.SetRow(badge, 0); Grid.SetColumn(badge, 1);
        Grid.SetRow(rightActions, 0); Grid.SetColumn(rightActions, 2);
        g.Children.Add(leftTabs); g.Children.Add(badge); g.Children.Add(rightActions);

        var wrapped = false;
        void ApplyWidth(double w)
        {
            if (w <= 0) return;
            var shouldWrap = w < wrapBelowWidth;
            if (shouldWrap == wrapped) return;
            wrapped = shouldWrap;
            if (shouldWrap && g.RowDefinitions.Count < 2)
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowSpacing = shouldWrap ? 6 : 0;
            Grid.SetRow(rightActions, shouldWrap ? 1 : 0);
            Grid.SetColumn(rightActions, shouldWrap ? 0 : 2);
            Grid.SetColumnSpan(rightActions, shouldWrap ? 3 : 1);
            rightActions.HorizontalAlignment = shouldWrap ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            if (!shouldWrap)
            {
                while (g.RowDefinitions.Count > 1)
                    g.RowDefinitions.RemoveAt(g.RowDefinitions.Count - 1);
            }
        }
        return (g, ApplyWidth);
    }

    public static (DropDownButton Button, Action<bool, string> Sync) CreateLocalizedRadioDropDown(
        string groupName,
        (string Key, string Zh, string En)[] options,
        string initialKey,
        Action<string> onSelect,
        string? glyph = null,
        string? accessKey = null)
    {
        var label = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var items = new RadioMenuFlyoutItem[options.Length];
        for (var i = 0; i < options.Length; i++)
        {
            var opt = options[i];
            var item = new RadioMenuFlyoutItem { GroupName = groupName, Tag = opt.Key, IsChecked = opt.Key == initialKey };
            item.Click += (_, _) => onSelect(opt.Key);
            flyout.Items.Add(item);
            items[i] = item;
        }
        var btn = new DropDownButton
        {
            Height = 32,
            MinHeight = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = flyout,
            Content = string.IsNullOrEmpty(glyph) ? (object)label : HStack(6, FluentIcon(glyph, 13), label)
        };
        if (!string.IsNullOrEmpty(accessKey)) btn.AccessKey = accessKey;

        void Sync(bool isEn, string currentKey)
        {
            for (var i = 0; i < options.Length; i++)
            {
                var text = isEn ? options[i].En : options[i].Zh;
                items[i].Text = text;
                var match = options[i].Key == currentKey;
                items[i].IsChecked = match;
                if (match) label.Text = text;
            }
        }
        return (btn, Sync);
    }

    public static void SyncRepeater(
        ItemsRepeater repeater,
        int newCount,
        ref int lastCount,
        Action<UIElement, int> bindRealized)
    {
        if (newCount == lastCount && newCount > 0)
        {
            for (var i = 0; i < newCount; i++)
            {
                if (repeater.TryGetElement(i) is { } el)
                    bindRealized(el, i);
            }
            return;
        }
        lastCount = newCount;
        repeater.ItemsSource = AotItemsVector.FromCount(newCount);
    }

    public static T StyleCardPanel<T>(T panel, Thickness? padding = null, double cornerRadius = 6) where T : Panel
    {
        var pad = padding ?? new Thickness(10, 6, 10, 6);
        var cr = new CornerRadius(cornerRadius);
        var bt = new Thickness(1);
        panel.Background = LiveCardSurface;
        if (panel is Grid g)
        {
            g.BorderBrush = LiveCardBorder;
            g.BorderThickness = bt;
            g.CornerRadius = cr;
            g.Padding = pad;
        }
        else if (panel is StackPanel sp)
        {
            sp.BorderBrush = LiveCardBorder;
            sp.BorderThickness = bt;
            sp.CornerRadius = cr;
            sp.Padding = pad;
        }
        return panel;
    }

    public static (Grid Container, TextBlock[] Labels, TextBlock[] Values, Action<double> ApplyWidth) CreateKpiStrip(
        int count,
        double wrapBelowWidth = 660,
        UIElement[]? customValueElements = null)
    {
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 0 };
        for (var i = 0; i < count; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var labels = new TextBlock[count];
        var values = new TextBlock[count];
        var cards = new Border[count];
        for (var i = 0; i < count; i++)
        {
            labels[i] = new TextBlock { FontSize = 11.5, Foreground = LiveSubtleText, TextTrimming = TextTrimming.CharacterEllipsis };
            values[i] = new TextBlock { FontSize = 18, FontWeight = FontWeights.Bold, Foreground = LivePrimaryText, TextTrimming = TextTrimming.CharacterEllipsis };
            var valHost = customValueElements != null && i < customValueElements.Length && customValueElements[i] != null
                ? customValueElements[i]
                : values[i];
            cards[i] = MakePanel(new StackPanel { Spacing = 3, Children = { labels[i], valHost } }, new Thickness(12, 8, 12, 8));
            Grid.SetColumn(cards[i], i);
            Grid.SetRow(cards[i], 0);
            grid.Children.Add(cards[i]);
        }

        var wrapped = false;
        void ApplyWidth(double width)
        {
            if (width <= 0) return;
            var shouldWrap = count >= 4 && width < wrapBelowWidth;
            if (shouldWrap == wrapped) return;
            wrapped = shouldWrap;
            var targetCols = shouldWrap ? 2 : count;
            var targetRows = shouldWrap ? (count + 1) / 2 : 1;
            while (grid.ColumnDefinitions.Count < targetCols)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            while (grid.RowDefinitions.Count < targetRows)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var i = 0; i < count; i++)
            {
                Grid.SetRow(cards[i], shouldWrap ? i / 2 : 0);
                Grid.SetColumn(cards[i], shouldWrap ? i % 2 : i);
            }
            while (grid.ColumnDefinitions.Count > targetCols)
                grid.ColumnDefinitions.RemoveAt(grid.ColumnDefinitions.Count - 1);
            while (grid.RowDefinitions.Count > targetRows)
                grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
            grid.RowSpacing = shouldWrap ? 8 : 0;
        }

        return (grid, labels, values, ApplyWidth);
    }

    public static (Grid Header, Action<double> ApplyWidth) CreateReflowHeaderBar(
        FrameworkElement left,
        FrameworkElement right,
        double wrapBelowWidth = 680,
        double columnSpacing = 10,
        double rowSpacing = 8)
    {
        left.VerticalAlignment = VerticalAlignment.Center;
        right.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnSpacing = columnSpacing, RowSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetRow(left, 0);
        Grid.SetColumn(left, 0);
        Grid.SetRow(right, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);

        var wrapped = false;
        void ApplyWidth(double width)
        {
            if (width <= 0) return;
            var shouldWrap = width < wrapBelowWidth;
            if (shouldWrap == wrapped) return;
            wrapped = shouldWrap;
            if (shouldWrap && grid.RowDefinitions.Count < 2)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowSpacing = shouldWrap ? rowSpacing : 0;
            Grid.SetColumnSpan(left, shouldWrap ? 2 : 1);
            Grid.SetRow(right, shouldWrap ? 1 : 0);
            Grid.SetColumn(right, shouldWrap ? 0 : 1);
            Grid.SetColumnSpan(right, shouldWrap ? 2 : 1);
            right.HorizontalAlignment = shouldWrap ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            if (!shouldWrap)
            {
                while (grid.RowDefinitions.Count > 1)
                    grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
            }
        }

        return (grid, ApplyWidth);
    }

    public static Button CreateToolbarButton(string glyph, string label, bool accent = false) =>
        CreateToolbarButton(glyph, label, out _, accent);

    public static Button CreateToolbarButton(string glyph, string label, out TextBlock labelBlock, bool accent = false)
    {
        labelBlock = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { FluentIcon(glyph, 13), labelBlock }
        };
        var btn = new Button
        {
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            Content = content
        };
        if (accent && TryGetStyle("AccentButtonStyle") is { } style)
            btn.Style = style;
        return btn;
    }

    public static (Grid Track, ColumnDefinition FillCol, ColumnDefinition RestCol, Border FillBar) CreateProportionalTrack(
        Brush fillBrush,
        double height = 4,
        double cornerRadius = 2)
    {
        var fillCol = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        var restCol = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        var track = new Grid
        {
            Height = height,
            CornerRadius = new CornerRadius(cornerRadius),
            Background = LiveSubCardBorder,
            ColumnDefinitions = { fillCol, restCol }
        };
        var bar = new Border
        {
            Background = fillBrush,
            CornerRadius = new CornerRadius(cornerRadius)
        };
        Grid.SetColumn(bar, 0);
        track.Children.Add(bar);
        return (track, fillCol, restCol, bar);
    }

    public static void SetProportionalTrack(ColumnDefinition fillCol, ColumnDefinition restCol, double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        fillCol.Width = new GridLength(clamped, GridUnitType.Star);
        restCol.Width = new GridLength(Math.Max(0.0001, 1.0 - clamped), GridUnitType.Star);
    }
}

/// <summary>
/// Cached zero-churn badge control for high-frequency polling rows and cards.
/// Derives from Grid (Border is sealed in WinUI 3) to avoid wrapper overhead.
/// </summary>
internal sealed partial class BadgeSlot : Grid
{
    private readonly TextBlock _label;
    private string? _text;
    private string? _status;
    private int _themeKey = -1;

    public BadgeSlot(string text = "", string status = "neutral", double fontSize = 11)
    {
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(6, 1.5, 6, 1.5);
        VerticalAlignment = VerticalAlignment.Center;
        _label = new TextBlock { FontSize = fontSize, FontWeight = FontWeights.SemiBold };
        Children.Add(_label);
        if (!string.IsNullOrEmpty(text))
            Set(text, status);
    }

    public void Set(string text, string status = "neutral")
    {
        var themeKey = (UiKit.IsDarkTheme ? 1 : 0) | (UiKit.IsHighContrast ? 2 : 0);
        if (themeKey == _themeKey &&
            string.Equals(_status, status, StringComparison.Ordinal) &&
            string.Equals(_text, text, StringComparison.Ordinal))
        {
            return;
        }
        _themeKey = themeKey;
        _status = status;
        _text = text;
        var (fg, bg) = UiKit.GetBadgeColors(status);
        Background = UiKit.BrushOf(bg);
        BorderBrush = UiKit.IsHighContrast ? UiKit.CardBorderBrush() : null;
        BorderThickness = UiKit.IsHighContrast ? new Thickness(1) : new Thickness(0);
        _label.Text = text;
        _label.Foreground = UiKit.BrushOf(fg);
    }

    public void SetVisible(bool visible)
    {
        var target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (Visibility != target) Visibility = target;
    }
}

/// <summary>
/// Non-generic NativeAOT/CsWinRT-safe pooling IElementFactory for WinUI 3 ItemsRepeater.
/// </summary>
internal sealed partial class PooledElementFactory : IElementFactory
{
    private readonly Func<UIElement> _create;
    private readonly Action<UIElement>? _onRecycle;
    private readonly int _maxPool;
    private readonly Stack<UIElement> _pool = new();

    public PooledElementFactory(Func<UIElement> create, Action<UIElement>? onRecycle = null, int maxPool = 16)
    {
        _create = create;
        _onRecycle = onRecycle;
        _maxPool = Math.Max(0, maxPool);
    }

    public int CreatedCount { get; private set; }

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        if (_pool.Count > 0) return _pool.Pop();
        CreatedCount++;
        return _create();
    }

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        if (args.Element is not { } el) return;
        _onRecycle?.Invoke(el);
        if (_pool.Count < _maxPool)
            _pool.Push(el);
    }

    public void TrimPool() => _pool.Clear();
}
