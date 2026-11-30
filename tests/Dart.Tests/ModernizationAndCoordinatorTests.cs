using System.Text;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed class ModernizationAndCoordinatorTests
{
    [Fact]
    public async Task OperationCoordinator_RunLatestAsync_CancelsSupersededOperationAndCompletesLatest()
    {
        using var coord = new OperationCoordinator();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstObservedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstTask = coord.RunLatestAsync("routing", async ct =>
        {
            firstEntered.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return "first";
            }
            catch (OperationCanceledException)
            {
                firstObservedCancel.TrySetResult();
                throw;
            }
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var secondTask = coord.RunLatestAsync("routing", async ct =>
        {
            await Task.Delay(20, ct);
            return "second";
        });

        await firstObservedCancel.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<OperationSupersededException>(() => firstTask);
        Assert.Equal("second", await secondTask);
    }

    [Fact]
    public async Task OperationCoordinator_RunExclusiveAsync_SerializesSameLane()
    {
        using var coord = new OperationCoordinator();
        var active = 0;
        var maxConcurrent = 0;
        var completed = 0;

        var tasks = Enumerable.Range(0, 6).Select(_ => coord.RunExclusiveAsync("lifecycle", async ct =>
        {
            var cur = Interlocked.Increment(ref active);
            int prevMax;
            do
            {
                prevMax = Volatile.Read(ref maxConcurrent);
            } while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrent, cur, prevMax) != prevMax);

            await Task.Delay(25, ct);
            Interlocked.Decrement(ref active);
            Interlocked.Increment(ref completed);
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxConcurrent);
        Assert.Equal(6, completed);
    }

    [Fact]
    public async Task OperationCoordinator_DistinctLanes_RunConcurrently()
    {
        using var coord = new OperationCoordinator();
        var laneAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaneA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var laneATask = coord.RunExclusiveAsync("probe", async ct =>
        {
            laneAEntered.TrySetResult();
            await releaseLaneA.Task.WaitAsync(ct);
        });

        await laneAEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(coord.IsLaneBusy("probe"));
        Assert.False(coord.IsLaneBusy("routing"));

        var routingResult = await coord.RunLatestAsync("routing", _ => Task.FromResult(42));
        Assert.Equal(42, routingResult);

        releaseLaneA.TrySetResult();
        await laneATask;
        Assert.False(coord.IsLaneBusy("probe"));
    }

    [Fact]
    public async Task OperationCoordinator_AcquireExclusiveGuardAndShutdown_WorkAsExpected()
    {
        using var coord = new OperationCoordinator();
        using (var guard = await coord.AcquireExclusiveGuardAsync("lifecycle"))
        {
            Assert.NotNull(guard);
            Assert.True(coord.IsLaneBusy("lifecycle"));
            Assert.False(coord.ShutdownToken.IsCancellationRequested);
        }
        Assert.False(coord.IsLaneBusy("lifecycle"));

        var runningEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runningTask = coord.RunLatestAsync("probe", async ct =>
        {
            runningEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        });

        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await coord.BeginShutdownAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runningTask);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coord.RunExclusiveAsync("lifecycle", _ => Task.CompletedTask));
    }

    [Theory]
    [InlineData("""{"up":1024,"down":2048}""", true, 1024, 2048)]
    [InlineData("""  {"down":9876543210,"up":1234567890,"extra":{"nested":1}}  """, true, 1234567890, 9876543210)]
    [InlineData("""{"up":0,"down":0}""", true, 0, 0)]
    [InlineData("""{"Up":11,"Down":22}""", true, 11, 22)]
    [InlineData("", false, 0, 0)]
    [InlineData("   \r\n", false, 0, 0)]
    [InlineData("[]", false, 0, 0)]
    [InlineData("{}", false, 0, 0)]
    [InlineData("""{"up":"bad"}""", false, 0, 0)]
    [InlineData("""{"up":123""", false, 0, 0)]
    public void ClashApiClient_TryParseTrafficLine_ParsesZeroAllocUtf8(
        string json, bool expectedOk, long expectedUp, long expectedDown)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var ok = ClashApiClient.TryParseTrafficLine(bytes, out var up, out var down);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedUp, up);
            Assert.Equal(expectedDown, down);
        }
    }

    [Fact]
    public void CoreManager_StripAnsi_FastPathsPlainStringsAndStripsEscapes()
    {
        var plain = "time=\"2026-01-01T00:00:00Z\" level=info msg=\"Start initial compatible provider\"";
        var strippedPlain = CoreManager.StripAnsi(plain);
        Assert.Same(plain, strippedPlain);

        var colored = "\x1b[32mINFO\x1b[0m [TCP] connected to example.com:443";
        Assert.Equal("INFO [TCP] connected to example.com:443", CoreManager.StripAnsi(colored));
    }

    [Fact]
    public void GeneratedComInterfaces_ShellFileDialogAndTaskScheduler_OperateCleanly()
    {
        var filters = new (string Name, string Spec)[]
        {
            ("YAML Profiles", "*.yaml;*.yml"),
            ("All Files", "*.*")
        };

        Assert.True(ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: false,
            suggestedFileName: "profile.yaml",
            defaultExtension: "yaml",
            filters: filters));

        Assert.True(ShellFileDialogCom.ProbeDialogConfiguration(
            isSave: true,
            suggestedFileName: "backup.dartbackup",
            defaultExtension: "dartbackup",
            filters: [("Dart Backup", "*.dartbackup")]));

        Assert.False(TaskSchedulerCom.TaskExists("__DartGeneratedComProbeNonExistentTask_9F1C__"));
    }

    [Fact]
    public void SpanRuleParsers_HandleLogicalRulesExtrasAndRuleLists()
    {
        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "  ip-cidr , 192.168.0.0/16 , DIRECT , no-resolve , src ",
            out var type, out var payload, out var target, out var extras));
        Assert.Equal("IP-CIDR", type);
        Assert.Equal("192.168.0.0/16", payload);
        Assert.Equal("DIRECT", target);
        Assert.Equal(["no-resolve", "src"], extras);

        Assert.True(CoreConfigBuilder.TrySplitClashRule(
            "AND,((DOMAIN-SUFFIX,example.com),(DST-PORT,443)),PROXY",
            out var lType, out var lPayload, out var lTarget, out var lExtras));
        Assert.Equal("AND", lType);
        Assert.Equal("((DOMAIN-SUFFIX,example.com),(DST-PORT,443))", lPayload);
        Assert.Equal("PROXY", lTarget);
        Assert.Empty(lExtras);

        var rawList = """
            payload:
              - '+.github.com' # inline comment
              - 'DOMAIN, api.example.com'
              - 'IP-CIDR, 10.0.0.0/8, no-resolve'
              - '2001:db8::/32'
              - '*.cdn.example.net'
            """;
        var clashRules = LocalRulesEngine.RuleListToClashRules(rawList, "direct");
        Assert.Contains("DOMAIN,api.example.com,DIRECT", clashRules);
        Assert.Contains("DOMAIN-SUFFIX,github.com,DIRECT", clashRules);
        Assert.Contains("DOMAIN-WILDCARD,*.cdn.example.net,DIRECT", clashRules);
        Assert.Contains("IP-CIDR,10.0.0.0/8,DIRECT,no-resolve", clashRules);
        Assert.Contains("IP-CIDR6,2001:db8::/32,DIRECT", clashRules);
    }
}
