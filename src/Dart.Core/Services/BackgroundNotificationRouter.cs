using Dart.Core.Localization;
using Dart.Core.Models;

namespace Dart.Core.Services;

public static class BackgroundNotificationRouter {
    public const int MaxWin32BalloonTitleLength = 63;
    public const int MaxWin32BalloonMessageLength = 255;
    public const int MaxWin32TooltipLength = 127;

    public static string TruncateForWin32(string? value, int maxLength) {
        if (string.IsNullOrEmpty(value) || maxLength <= 0) return "";
        if (value.Length <= maxLength) return value;
        if (maxLength == 1) return value[..1];
        return string.Concat(value.AsSpan(0, maxLength - 1), "…");
    }

    public static bool TryDeliver(
        bool notificationsEnabled,
        string title,
        string message,
        bool isError,
        string targetTab,
        Func<string, string, string, bool> tryWinRt,
        Func<string, string, bool, string, bool>? tryTrayBalloon) {
        if (!notificationsEnabled) return false;
        var resolvedTab = string.IsNullOrWhiteSpace(targetTab) ? "dashboard" : targetTab;
        if (tryWinRt(title, message, resolvedTab)) return true;
        if (tryTrayBalloon == null) return false;
        var safeTitle = TruncateForWin32(title, MaxWin32BalloonTitleLength);
        var safeMessage = TruncateForWin32(message, MaxWin32BalloonMessageLength);
        return tryTrayBalloon(safeTitle, safeMessage, isError, resolvedTab);
    }

    public static string FormatTrayStoppedTooltip(StartupIssueKind issueKind, string? lang) {
        var key = issueKind switch {
            StartupIssueKind.TunAutoResumeSkipped => "tray.startupTunAuth",
            StartupIssueKind.CoreStartFailed => "tray.startupCoreFailed",
            StartupIssueKind.InitializationFailed => "tray.startupInitFailed",
            _ => null
        };
        if (key == null) return AppConstants.AppName;
        return TruncateForWin32($"{AppConstants.AppName}\n⚠ {I18n.T(key, lang)}", MaxWin32TooltipLength);
    }
}
