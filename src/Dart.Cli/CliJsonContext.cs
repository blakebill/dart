using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;

namespace Dart.Cli;

internal sealed class McpServerInfo {
    public string Name { get; set; } = "dart-network-control";
    public string Version { get; set; } = DartCliBuildInfo.Version;
}

internal sealed class McpToolsCapability {
    public bool ListChanged { get; set; }
}

internal sealed class McpServerCapabilities {
    public McpToolsCapability Tools { get; set; } = new();
}

internal sealed class McpInitializeResult {
    public string ProtocolVersion { get; set; } = "2024-11-05";
    public McpServerCapabilities Capabilities { get; set; } = new();
    public McpServerInfo ServerInfo { get; set; } = new();
}

internal sealed class McpToolDefinition {
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonElement InputSchema { get; set; }
}

internal sealed class McpToolsListResult {
    public List<McpToolDefinition> Tools { get; set; } = [];
}

internal sealed class McpContentBlock {
    public string Type { get; set; } = "text";
    public string Text { get; set; } = "";
}

internal sealed class McpCallToolResult {
    public List<McpContentBlock> Content { get; set; } = [];
    public bool IsError { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(ControlRpcRequest))]
[JsonSerializable(typeof(ControlRpcResponse))]
[JsonSerializable(typeof(ControlRpcResultData))]
[JsonSerializable(typeof(McpInitializeResult))]
[JsonSerializable(typeof(McpToolsListResult))]
[JsonSerializable(typeof(McpCallToolResult))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class CliJsonContext : JsonSerializerContext {
    private static CliJsonContext? _compact;
    public static CliJsonContext Compact =>
        _compact ??= new(new JsonSerializerOptions(Default.Options) { WriteIndented = false, TypeInfoResolver = null });
}
