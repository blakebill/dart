namespace Dart.Core.Models;

public sealed class UiSelfTestCheckResult
{
    public string Name { get; set; } = "";
    public bool Passed { get; set; }
    public double DurationMs { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class UiSelfTestReport
{
    public bool Passed { get; set; }
    public string AppVersion { get; set; } = "";
    public bool IsNativeAot { get; set; }
    public string RuntimeDescription { get; set; } = "";
    public double TotalDurationMs { get; set; }
    public int UnhandledExceptionCount { get; set; }
    public List<string> UnhandledExceptions { get; set; } = [];
    public Dictionary<string, double> MetricsMs { get; set; } = [];
    public List<UiSelfTestCheckResult> Checks { get; set; } = [];
}
