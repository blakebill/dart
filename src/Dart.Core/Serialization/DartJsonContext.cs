using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Smart;

namespace Dart.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters =
    [
        typeof(FlexibleInt32Converter),
        typeof(FlexibleNullableInt32Converter),
        typeof(FlexibleInt64Converter),
        typeof(FlexibleNullableInt64Converter),
        typeof(FlexibleBoolConverter),
        typeof(FlexibleNullableBoolConverter)
    ],
    WriteIndented = true)]
[JsonSerializable(typeof(AppStoreIndex))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SubscriptionPayload))]
[JsonSerializable(typeof(HydratedSubscription))]
[JsonSerializable(typeof(CustomNodeRecord))]
[JsonSerializable(typeof(CustomRuleSetPayload))]
[JsonSerializable(typeof(HydratedCustomRuleSet))]
[JsonSerializable(typeof(ProfileHistoryEnvelope))]
[JsonSerializable(typeof(BackupDocument))]
[JsonSerializable(typeof(ActiveSessionInfo))]
[JsonSerializable(typeof(ConnectionsResponse))]
[JsonSerializable(typeof(ClashProxyState))]
[JsonSerializable(typeof(ClashProxiesResponse))]
[JsonSerializable(typeof(ClashDelayResponse))]
[JsonSerializable(typeof(ClashConfigsResponse))]
[JsonSerializable(typeof(ClashRulesResponse))]
[JsonSerializable(typeof(ClashVersionResponse))]
[JsonSerializable(typeof(FletchLogEnvelope))]
[JsonSerializable(typeof(FletchInfoResponse))]
[JsonSerializable(typeof(DnsRecordItem))]
[JsonSerializable(typeof(DnsRecordsSnapshot))]
[JsonSerializable(typeof(FletchGeodataCompileResult))]
[JsonSerializable(typeof(FletchGeodataInspectResult))]
[JsonSerializable(typeof(DialFeedbackResponse))]
[JsonSerializable(typeof(TrafficSample))]
[JsonSerializable(typeof(NetworkDiagResult))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(IpifyResponseDto))]
[JsonSerializable(typeof(SmartStoreDocument))]
[JsonSerializable(typeof(Dart.Core.Runtime.TunHelperStartRequest))]
[JsonSerializable(typeof(UiSelfTestReport))]
[JsonSerializable(typeof(UiSelfTestCheckResult))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, long>>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
public partial class DartJsonContext : JsonSerializerContext
{
    public static readonly DartJsonContext Compact = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new FlexibleInt32Converter(),
            new FlexibleNullableInt32Converter(),
            new FlexibleInt64Converter(),
            new FlexibleNullableInt64Converter(),
            new FlexibleBoolConverter(),
            new FlexibleNullableBoolConverter()
        },
        WriteIndented = false
    });
}
