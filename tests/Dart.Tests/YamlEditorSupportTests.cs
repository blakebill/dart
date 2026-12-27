using System.Text;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Services;
using Dart.Core.Storage;
using Xunit;
using YamlDotNet.Core;

namespace Dart.Tests;

public sealed class YamlEditorSupportTests : IDisposable
{
    private readonly string _tempDir;

    public YamlEditorSupportTests()
    {
        _tempDir = Path.Combine(AppContext.BaseDirectory, "test-yaml-ed-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void TokenizeLine_CoversAllYamlTokenKindsLosslessly()
    {
        string[] sampleLines = [
            "# Mihomo / Clash Meta Configuration",
            "mixed-port: 7890 # inline comment",
            "allow-lan: false",
            "enable: true",
            "empty-val: null",
            "tilde-val: ~",
            "external-controller: \"127.0.0.1:9090\"",
            "  - 'https://dns.google/dns-query'",
            "  - { name: \"HK-01\", port: 443, tls: true, anchor: &a1, alias: *a1 }",
            "  <<: *a1",
            "---",
            "script: |-",
            "  - DOMAIN-SUFFIX,example.com,PROXY"
        ];

        List<YamlTokenSpan> tokens = [];
        foreach (var line in sampleLines)
        {
            YamlEditorSupport.TokenizeLine(line.AsSpan(), tokens);
            var reconstructed = string.Concat(tokens.Select(t => line.Substring(t.Start, t.Length)));
            Assert.Equal(line, reconstructed);
            for (var i = 1; i < tokens.Count; i++)
                Assert.Equal(tokens[i - 1].Start + tokens[i - 1].Length, tokens[i].Start);
        }

        YamlEditorSupport.TokenizeLine("mixed-port: 7890 # port".AsSpan(), tokens);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Key && "mixed-port: 7890 # port".Substring(t.Start, t.Length) == "mixed-port");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Punctuation && "mixed-port: 7890 # port".Substring(t.Start, t.Length) == ":");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Number && "mixed-port: 7890 # port".Substring(t.Start, t.Length) == "7890");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Comment && "mixed-port: 7890 # port".Substring(t.Start, t.Length) == "# port");

        YamlEditorSupport.TokenizeLine("allow-lan: false".AsSpan(), tokens);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Boolean && "allow-lan: false".Substring(t.Start, t.Length) == "false");

        YamlEditorSupport.TokenizeLine("empty-val: null".AsSpan(), tokens);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Null && "empty-val: null".Substring(t.Start, t.Length) == "null");

        YamlEditorSupport.TokenizeLine("  - \"https://dns.google/dns-query\"".AsSpan(), tokens);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.ListDash);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.String);
        Assert.DoesNotContain(tokens, t => t.Kind == YamlTokenKind.Key);
    }

    [Fact]
    public void TokenizeSlice_PreservesTokensAcrossHorizontalScroll()
    {
        const string fullLine = "  - { name: \"HK-01\", port: 443, tls: true }";
        var start = 12;
        var end = fullLine.Length;
        var slice = fullLine[start..end];

        List<YamlTokenSpan> tokens = [];
        YamlEditorSupport.TokenizeSlice(fullLine, start, end, slice, tokens);

        var reconstructed = string.Concat(tokens.Select(t => slice.Substring(t.Start, t.Length)));
        Assert.Equal(slice, reconstructed);
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.String && slice.Substring(t.Start, t.Length) == "\"HK-01\"");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Key && slice.Substring(t.Start, t.Length) == "port");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Number && slice.Substring(t.Start, t.Length) == "443");
        Assert.Contains(tokens, t => t.Kind == YamlTokenKind.Boolean && slice.Substring(t.Start, t.Length) == "true");
    }

    [Fact]
    public void ValidateYaml_ReportsExactLineAndColumnAndFormatsLocalizedSummary()
    {
        const string invalidYaml = """
            mixed-port: 7890
            proxies:
              proxies: name: "HK-01" server: hk.example.com
            """;

        var diagEn = YamlEditorSupport.ValidateYaml(invalidYaml, isEn: true);
        Assert.NotNull(diagEn);
        Assert.True(diagEn.Value.HasLocation);
        Assert.Equal(3, diagEn.Value.Line);
        Assert.True(diagEn.Value.Column >= 1);
        Assert.StartsWith("Line 3, Col ", diagEn.Value.FormatSummary(isEn: true), StringComparison.Ordinal);

        var diagZh = YamlEditorSupport.ValidateYaml(invalidYaml, isEn: false);
        Assert.NotNull(diagZh);
        Assert.StartsWith("第 3 行，第 ", diagZh.Value.FormatSummary(isEn: false), StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateYaml_SkipsBase64AndShareLinkSubscriptionsWhenAllowed()
    {
        var shareLinks = "vless://11111111-2222-3333-4444-555555555555@jp.example.com:443?security=tls#JP\n" +
                         "trojan://pass@sg.example.com:443#SG";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(shareLinks));

        Assert.True(SubscriptionService.IsNonYamlSubscriptionContent(shareLinks));
        Assert.True(SubscriptionService.IsNonYamlSubscriptionContent(b64));
        Assert.Null(YamlEditorSupport.ValidateYaml(shareLinks, isEn: true, allowNonYamlSubscription: true));
        Assert.Null(YamlEditorSupport.ValidateYaml(b64, isEn: true, allowNonYamlSubscription: true));

        const string brokenClash = "proxies:\n  - name: [broken\n";
        Assert.False(SubscriptionService.IsNonYamlSubscriptionContent(brokenClash));
        Assert.NotNull(YamlEditorSupport.ValidateYaml(brokenClash, isEn: true, allowNonYamlSubscription: true));
    }

    [Fact]
    public void TryFormatYaml_NormalizesIndentationPreservesCommentsAndRejectsInvalidYaml()
    {
        const string messyYaml = "# Top comment\nmixed-port:    7890   \ndns:\n    # DNS comment\n    enable:   true\n    nameserver:\n        -   https://dns.google/dns-query\n        -   223.5.5.5  \n";

        var ok = YamlEditorSupport.TryFormatYaml(messyYaml, isEn: true, out var formatted, out var err);
        Assert.True(ok);
        Assert.Null(err);
        Assert.Contains("# Top comment", formatted, StringComparison.Ordinal);
        Assert.Contains("  # DNS comment", formatted, StringComparison.Ordinal);
        Assert.Contains("mixed-port: 7890", formatted, StringComparison.Ordinal);
        Assert.Contains("  enable: true", formatted, StringComparison.Ordinal);
        Assert.Contains("    - https://dns.google/dns-query", formatted, StringComparison.Ordinal);
        Assert.Null(YamlEditorSupport.ValidateYaml(formatted, isEn: true));

        const string invalidYaml = "proxies:\n  - name: [unterminated\n";
        var badOk = YamlEditorSupport.TryFormatYaml(invalidYaml, isEn: true, out var unchanged, out var badErr);
        Assert.False(badOk);
        Assert.NotNull(badErr);
        Assert.True(badErr.Value.HasLocation);
        Assert.Equal(invalidYaml, unchanged);
    }

    [Fact]
    public void ClashYamlParser_And_SubscriptionService_SurfaceYamlSyntaxErrorWithLineAndColumn()
    {
        const string brokenYaml = """
            mixed-port: 7890
            proxies:
              - name: "HK-01"
                type: socks5
                server: [unterminated
            """;

        var clash = ClashYamlParser.Parse(brokenYaml);
        Assert.False(clash.IsClash);
        Assert.NotNull(clash.SyntaxError);
        Assert.True(clash.SyntaxError.Value.HasLocation);
        Assert.True(clash.SyntaxError.Value.Line >= 5);

        var parsed = SubscriptionService.ParseContent(brokenYaml);
        Assert.NotNull(parsed.YamlSyntaxError);
        Assert.Equal(clash.SyntaxError.Value.Line, parsed.YamlSyntaxError.Value.Line);
    }

    [Fact]
    public async Task SaveRawSubscriptionContentAsync_ThrowsStructuredYamlErrorInsteadOfGenericMissingNodes()
    {
        var dir = Path.Combine(_tempDir, "sub-save-syntax");
        var noBin = Path.Combine(_tempDir, "no-bin-sub");
        Directory.CreateDirectory(noBin);

        using var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        ctrl.Store.UpdateSettings(s => s.Language = "en");

        const string validYaml = """
            proxies:
              - name: HK-01
                type: socks5
                server: 1.2.3.4
                port: 1080
            """;
        var parsedValid = SubscriptionService.ParseContent(validYaml);
        var sub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "test-yaml-sub",
            Name = "TestProfile",
            Format = parsedValid.Format,
            Nodes = parsedValid.Nodes,
            Raw = validYaml
        }, makeActiveIfNone: true);

        const string brokenYaml = """
            proxies:
              - name: HK-01
                type: socks5
                server: [broken
            """;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ctrl.SaveRawSubscriptionContentAsync(sub.Id, brokenYaml, applyToRuntime: false));

        Assert.True(YamlEditorSupport.TryExtractDiagnostic(ex, isEn: true, out var diag));
        Assert.True(diag.HasLocation);
        Assert.True(diag.Line >= 4);
        Assert.DoesNotContain("no supported nodes", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Line {diag.Line}, Col ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MainConfigValidation_PreservesStructuredYamlDiagnosticMetadata()
    {
        var settings = new AppSettings();
        const string brokenMainYaml = """
            mixed-port: 7890
            dns:
              nameserver: [broken
            """;

        var ex = Assert.Throws<InvalidDataException>(() =>
            CoreConfigBuilder.ValidateAndApplyMainConfigToSettings(brokenMainYaml, settings, isEn: true));

        Assert.IsAssignableFrom<YamlException>(ex.InnerException);
        Assert.True(YamlEditorSupport.TryExtractDiagnostic(ex, isEn: true, out var diag));
        Assert.True(diag.HasLocation);
        Assert.True(diag.Line >= 3);
        Assert.Contains($"Line {diag.Line}, Col ", ex.Message, StringComparison.Ordinal);
    }
}
