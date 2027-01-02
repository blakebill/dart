using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.SystemIntegration;
using static System.IO.Path;
using static Dart.Core.Models.Rt;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Srv = Dart.Core.Runtime.ElevatedTunHelperServer;

namespace Dart.Core.Runtime;

internal sealed class ElevatedTunHelperClient : IDisposable {
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lock _disconnectLock = new();
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readerCts;
    private volatile TaskCompletionSource<string>? _pendingReply;
    private volatile int _remoteCorePid;
    private int _disposed;

    public bool IsConnected => _pipe is { IsConnected: true };
    public int? RemoteCorePid => _remoteCorePid is > 0 and var pid ? pid : null;
    public event Action<string>? LogLineReceived;
    public event Action<int>? RemoteProcessExited;

    private static string ExtractErr(string reply, string fb) =>
        (reply.StartsWith("ERR ", Ord) ? reply[4..] : reply) is var m && HasText(m) ? m : fb;

    private static string SerializeRequestBase64(TunHelperStartRequest request) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, Jc.Compact.TunHelperStartRequest));

    public async Task EnsureConnectedAsync(string runtimeDir, string? coreBinPath, string lang, CancellationToken ct) {
        await CA(_lifecycleLock.WaitAsync(ct));
        try {
            var exe = Srv.ResolveSourceHelperExecutablePath();
            if (Blank(exe) || !File.Exists(exe))
                throw new InvalidOperationException("Cannot locate DartTunHelper.exe to start Dart TUN service.");
            var sid = Win32Native.TryGetCurrentUserSid()
                ?? throw new InvalidOperationException("Cannot resolve current Windows user SID.");
            var matching = Srv.IsServiceInstalledAndMatching(exe, coreBinPath, sid, out _);
            if (IsConnected && matching) return;
            if (IsConnected) await CA(TryAsync(() => SendCommandAsync("QUIT", 2000, default)));
            DisconnectInternal();
            if (!matching || !Srv.TryStartInstalledServiceWithoutElevation(out _)) {
                await CA(AdminService.IsAdministrator()
                    ? Task.Run(() => Srv.InstallAndStartService(sid, coreBinPath, runtimeDir), ct)
                    : InstallServiceViaUacAsync(exe, coreBinPath, runtimeDir, sid, lang, ct));
            }
            var client = new NamedPipeClientStream(
                ".", Srv.BuildServicePipeName(sid), PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
            var sw = Stopwatch.StartNew();
            Exception? lastErr = null;
            var tryN = 0;
            while (sw.ElapsedMilliseconds < 12_000) {
                ct.ThrowIfCancellationRequested();
                try {
                    await CA(client.ConnectAsync(500, ct));
                    lastErr = null;
                    break;
                } catch (Exception ex) when (ex is TimeoutException or IOException) {
                    lastErr = ex;
                    if (matching && tryN++ < 2 && sw.ElapsedMilliseconds >= 800)
                        Srv.TryStartInstalledServiceWithoutElevation(out _);
                    await CA(Task.Delay(120, ct));
                }
            }
            if (!client.IsConnected) {
                client.Dispose();
                throw new TimeoutException(lang == "en"
                    ? $"Timed out connecting to Dart TUN service ({lastErr?.Message ?? "no response"})."
                    : $"连接 Dart TUN 系统服务超时（{lastErr?.Message ?? "无响应"}）。");
            }
            if (OperatingSystem.IsWindows() && !Win32Native.TryVerifyNamedPipeServerIsPrivileged(client.SafePipeHandle, out _)) {
                client.Dispose();
                throw new UnauthorizedAccessException(lang == "en"
                    ? "Refused Dart TUN service pipe owned by an unprivileged process."
                    : "拒绝连接非特权进程创建的 Dart TUN 服务管道。");
            }
            lock (_disconnectLock) {
                _pipe = client;
                _writer = new(client, Utf8NoBom, 4096, true) { AutoFlush = true };
                _readerCts = new();
                StartReaderLoop(client, _readerCts.Token);
            }
            if (!Eq(await CA(SendCommandAsync("PING", 5000, ct)), "PONG")) {
                DisconnectInternal();
                throw new IOException("Unexpected Dart TUN service handshake response.");
            }
        } finally {
            _lifecycleLock.Release();
        }
    }

    private static async Task InstallServiceViaUacAsync(
        string exe, string? coreBin, string? rtDir, string sid, string lang, CancellationToken ct) {
        var errFile = Combine(GetTempPath(), $"dart-tun-svc-{Guid.NewGuid():N}.err");
        var args = $"{Srv.InstallServiceSwitchArg} --owner-sid \"{sid}\""
            + (HasText(coreBin) ? $" --core-bin \"{coreBin}\"" : "")
            + (HasText(rtDir) ? $" --runtime-dir \"{rtDir}\"" : "")
            + $" --error-file \"{errFile}\"";
        try {
            var (started, exitCode, declined) = await CA(AdminService.RunElevatedProcessAsync(exe, args, 25_000, ct));
            if (declined) {
                throw new TunElevationCanceledException(lang == "en"
                    ? "Administrator authorization was canceled."
                    : "已取消管理员授权，未启用 Dart TUN。");
            }
            if (!started) throw new InvalidOperationException("Failed to launch Dart TUN service installer.");
            if (exitCode == 0) return;
            var det = Try(() => File.Exists(errFile) ? File.ReadAllText(errFile, Utf8).Trim() : "", "");
            var prefix = lang == "en"
                ? $"Failed to install or start Dart TUN service (exit code {exitCode})"
                : $"安装或启动 Dart TUN 系统服务失败（错误码 {exitCode}）";
            throw new InvalidOperationException(HasText(det) ? $"{prefix}: {det}" : prefix);
        } finally {
            Fu.TryDelete(errFile);
        }
    }

    public async Task<int> StartCoreAsync(TunHelperStartRequest request, CancellationToken ct) {
        var reply = await CA(SendCommandAsync("START " + SerializeRequestBase64(request), 12_000, ct));
        if (reply.StartsWith("STARTED ", Ord) && int.TryParse(reply[8..].Trim(), out var pid) && pid > 0)
            return _remoteCorePid = pid;
        throw new InvalidOperationException(ExtractErr(reply, "Dart TUN service failed to start core."));
    }

    public async Task StopCoreAsync() {
        _remoteCorePid = 0;
        if (!IsConnected) return;
        try {
            await CA(SendCommandAsync("STOP", 8000, default));
        } catch {
            DisconnectInternal();
        }
    }

    public async Task DisconnectGracefullyAsync() {
        _remoteCorePid = 0;
        if (IsConnected) await CA(TryAsync(() => SendCommandAsync("QUIT", 2500, default)));
        DisconnectInternal();
    }

    public async Task SyncGeoDataAsync(string coreDataDir, CancellationToken ct) {
        if (!IsConnected || Blank(coreDataDir)) return;
        var b64 = Convert.ToBase64String(Utf8.GetBytes(coreDataDir));
        var reply = await CA(SendCommandAsync("SYNC_GEODATA " + b64, 15_000, ct));
        if (!Eq(reply, "OK")) throw new IOException(ExtractErr(reply, "Dart TUN service failed to sync GeoData."));
    }

    public async Task<bool> ReloadConfigAsync(TunHelperStartRequest request, CancellationToken ct) {
        if (!IsConnected) return false;
        var reply = await CA(SendCommandAsync("RELOAD " + SerializeRequestBase64(request), 12_000, ct));
        if (Eq(reply, "OK")) return true;
        throw new IOException(ExtractErr(reply, "Dart TUN service failed to reload config.yaml."));
    }

    internal void AttachPipeForTest(NamedPipeClientStream pipe, StreamWriter writer) {
        lock (_disconnectLock) (_pipe, _writer) = (pipe, writer);
    }

    public void ShutdownSync() => ShutdownSyncCore(allowDisposing: false);

    private void ShutdownSyncCore(bool allowDisposing) {
        _remoteCorePid = 0;
        var locked = false;
        Try(() => { if (allowDisposing || Volatile.Read(ref _disposed) == 0) locked = _writeLock.Wait(200); });
        try {
            if (locked && _writer != null && IsConnected) Try(() => _writer.WriteLine("QUIT"));
            DisconnectInternal();
        } finally {
            if (locked) Try(() => _writeLock.Release());
        }
    }

    private async Task<string> SendCommandAsync(string cmd, int timeoutMs, CancellationToken ct) {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await CA(_writeLock.WaitAsync(ct));
        try {
            if (_writer == null || !IsConnected) throw new IOException("Dart TUN service pipe is not connected.");
            using var tc = TimeoutCts(timeoutMs, ct);
            _pendingReply = tcs;
            await CA(_writer.WriteLineAsync(cmd.AsMemory(), tc.Token));
            await CA(_writer.FlushAsync(tc.Token));
            return await CA(tcs.Task.WaitAsync(tc.Token));
        } catch {
            DisconnectInternal();
            throw;
        } finally {
            if (ReferenceEquals(_pendingReply, tcs)) _pendingReply = null;
            Try(() => _writeLock.Release());
        }
    }

    private void StartReaderLoop(NamedPipeClientStream pipe, CancellationToken token) => _ = Task.Run(async () => {
        try {
            using var r = new StreamReader(pipe, Utf8NoBom, false, 8192, true);
            while (!token.IsCancellationRequested && pipe.IsConnected && await r.ReadLineAsync(token) is { } line) {
                if (line.StartsWith("LOG ", Ord)) {
                    var b64 = line.AsSpan(4).Trim();
                    if (b64.Length == 0) continue;
                    var buf = ArrayPool<byte>.Shared.Rent((b64.Length + 3) / 4 * 3);
                    try {
                        if (Convert.TryFromBase64Chars(b64, buf, out var w))
                            LogLineReceived?.Invoke(Utf8.GetString(buf, 0, w));
                    } catch {
                    } finally {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                } else if (line.StartsWith("EXITED ", Ord)) {
                    _ = int.TryParse(line[7..].Trim(), out var code);
                    _remoteCorePid = 0;
                    RemoteProcessExited?.Invoke(code);
                } else {
                    Interlocked.Exchange(ref _pendingReply, null)?.TrySetResult(line);
                }
            }
        } catch {
        } finally {
            Interlocked.Exchange(ref _pendingReply, null)?.TrySetException(new IOException("Dart TUN service disconnected."));
            var had = Interlocked.Exchange(ref _remoteCorePid, 0) > 0;
            if (ReferenceEquals(_pipe, pipe)) DisconnectInternal();
            if (had) RemoteProcessExited?.Invoke(-1);
        }
    }, token);

    private void DisconnectInternal() {
        CancellationTokenSource? cts;
        StreamWriter? writer;
        NamedPipeClientStream? pipe;
        lock (_disconnectLock) {
            _remoteCorePid = 0;
            (cts, writer, pipe) = (_readerCts, _writer, _pipe);
            (_readerCts, _writer, _pipe) = (null, null, null);
        }
        Try(() => cts?.Cancel());
        Try(() => cts?.Dispose());
        Try(() => writer?.Dispose());
        Try(() => pipe?.Dispose());
    }

    public void Dispose() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ShutdownSyncCore(allowDisposing: true);
        Try(_lifecycleLock.Dispose);
        Try(_writeLock.Dispose);
    }
}
