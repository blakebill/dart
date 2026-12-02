using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

/// <summary>
/// IPC client used by <see cref="CoreManager"/> to communicate with <see cref="ElevatedTunHelperServer"/>
/// running as the <c>LocalSystem</c> <c>DartTunService</c> Windows Service — zero GUI restart and zero
/// repeated UAC prompts after one-time service installation.
/// </summary>
internal sealed class ElevatedTunHelperClient : IDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readerCts;
    private volatile TaskCompletionSource<string>? _pendingReply;
    private volatile int _remoteCorePid;
    private int _disposed;

    public bool IsConnected => _pipe is { IsConnected: true };
    public int? RemoteCorePid
    {
        get
        {
            var pid = _remoteCorePid;
            return pid > 0 ? pid : null;
        }
    }

    public event Action<string>? LogLineReceived;
    public event Action<int>? RemoteProcessExited;

    public async Task EnsureConnectedAsync(string runtimeDir, string? coreBinPath, string lang, CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("Cannot locate Dart.exe to start Dart TUN service.");

            var ownerSid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrWhiteSpace(ownerSid))
                throw new InvalidOperationException("Cannot resolve current Windows user SID.");

            // 1. Always verify Dart.exe & active core binary hashes against %ProgramFiles%\DartTunService
            //    even when the pipe is already connected, so core upgrades or dual-core switches re-stage immediately.
            var matching = ElevatedTunHelperServer.IsServiceInstalledAndMatching(exePath, coreBinPath, ownerSid, out _);
            if (IsConnected && matching)
                return;

            if (IsConnected)
            {
                try { await SendCommandAsync("QUIT", 2000, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            DisconnectInternal();

            var needsInstall = !matching;
            if (!needsInstall)
            {
                if (!ElevatedTunHelperServer.TryStartInstalledServiceWithoutElevation(out _))
                    needsInstall = true;
            }

            // 2. One-time install/upgrade path: stage binaries into admin-only %ProgramFiles%\DartTunService
            //    and register DartTunService as LocalSystem (Demand-Start)
            if (needsInstall)
            {
                if (AdminService.IsAdministrator())
                {
                    await Task.Run(() => ElevatedTunHelperServer.InstallAndStartService(ownerSid, coreBinPath, runtimeDir), ct).ConfigureAwait(false);
                }
                else
                {
                    await InstallServiceViaUacAsync(exePath, coreBinPath, runtimeDir, ownerSid, lang, ct).ConfigureAwait(false);
                }
            }

            // 3. Connect to DartTunService's restricted Named Pipe with Identification impersonation level only
            var pipeName = ElevatedTunHelperServer.BuildServicePipeName(ownerSid);
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            var sw = Stopwatch.StartNew();
            Exception? lastErr = null;
            while (sw.ElapsedMilliseconds < 12_000)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await client.ConnectAsync(500, ct).ConfigureAwait(false);
                    lastErr = null;
                    break;
                }
                catch (TimeoutException ex)
                {
                    lastErr = ex;
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    lastErr = ex;
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
            }

            if (!client.IsConnected)
            {
                client.Dispose();
                throw new TimeoutException(
                    lang == "en"
                        ? $"Timed out connecting to Dart TUN service ({lastErr?.Message ?? "no response"})."
                        : $"连接 Dart TUN 系统服务超时（{lastErr?.Message ?? "无响应"}）。");
            }

            _pipe = client;
            _writer = new StreamWriter(client, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            _readerCts = new CancellationTokenSource();
            StartReaderLoop(client, _readerCts.Token);

            var pingReply = await SendCommandAsync("PING", 5000, ct).ConfigureAwait(false);
            if (!string.Equals(pingReply, "PONG", StringComparison.Ordinal))
            {
                DisconnectInternal();
                throw new IOException($"Unexpected Dart TUN service handshake response: {pingReply}");
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static async Task InstallServiceViaUacAsync(string exePath, string? coreBinPath, string? runtimeDir, string ownerSid, string lang, CancellationToken ct)
    {
        var errFile = Path.Combine(Path.GetTempPath(), $"dart-tun-svc-{Guid.NewGuid():N}.err");
        var coreArg = !string.IsNullOrWhiteSpace(coreBinPath) ? $" --core-bin \"{coreBinPath}\"" : "";
        var runtimeArg = !string.IsNullOrWhiteSpace(runtimeDir) ? $" --runtime-dir \"{runtimeDir}\"" : "";
        Process? proc;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{ElevatedTunHelperServer.InstallServiceSwitchArg} --owner-sid \"{ownerSid}\"{coreArg}{runtimeArg} --error-file \"{errFile}\"",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            proc = Process.Start(psi);
            if (proc == null)
                throw new InvalidOperationException("Failed to launch Dart TUN service installer.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            FileUtils.TryDelete(errFile);
            throw new TunElevationCanceledException(
                lang == "en"
                    ? "Administrator authorization was canceled."
                    : "已取消管理员授权，未启用 Dart TUN。");
        }
        catch
        {
            FileUtils.TryDelete(errFile);
            throw;
        }

        using (proc)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    var detail = "";
                    try
                    {
                        if (File.Exists(errFile))
                            detail = File.ReadAllText(errFile, Encoding.UTF8).Trim();
                    }
                    catch { }
                    var detailSuffix = string.IsNullOrWhiteSpace(detail) ? "" : $": {detail}";
                    throw new InvalidOperationException(
                        lang == "en"
                            ? $"Failed to install or start Dart TUN service (exit code {proc.ExitCode}){detailSuffix}"
                            : $"安装或启动 Dart TUN 系统服务失败（错误码 {proc.ExitCode}）{detailSuffix}");
                }
            }
            finally
            {
                FileUtils.TryDelete(errFile);
            }
        }
    }

    public async Task<int> StartCoreAsync(TunHelperStartRequest request, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(request, DartJsonContext.Compact.TunHelperStartRequest);
        var reply = await SendCommandAsync("START " + Convert.ToBase64String(jsonBytes), 12_000, ct).ConfigureAwait(false);
        if (reply.StartsWith("STARTED ", StringComparison.Ordinal) &&
            int.TryParse(reply[8..].Trim(), out var pid) && pid > 0)
        {
            _remoteCorePid = pid;
            return pid;
        }
        var msg = reply.StartsWith("ERR ", StringComparison.Ordinal) ? reply[4..] : reply;
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "Dart TUN service failed to start core." : msg);
    }

    public async Task StopCoreAsync()
    {
        _remoteCorePid = 0;
        if (!IsConnected) return;
        try
        {
            await SendCommandAsync("STOP", 8000, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            DisconnectInternal();
        }
    }

    public async Task DisconnectGracefullyAsync()
    {
        _remoteCorePid = 0;
        if (IsConnected)
        {
            try
            {
                await SendCommandAsync("QUIT", 2500, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }
        DisconnectInternal();
    }

    public async Task SyncGeoDataAsync(string coreDataDir, CancellationToken ct)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(coreDataDir)) return;
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(coreDataDir));
        var reply = await SendCommandAsync("SYNC_GEODATA " + b64, 15_000, ct).ConfigureAwait(false);
        if (!string.Equals(reply, "OK", StringComparison.Ordinal))
        {
            var msg = reply.StartsWith("ERR ", StringComparison.Ordinal) ? reply[4..] : reply;
            throw new IOException(string.IsNullOrWhiteSpace(msg) ? "Dart TUN service failed to sync GeoData." : msg);
        }
    }

    public void ShutdownSync()
    {
        _remoteCorePid = 0;
        var locked = false;
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
                locked = _writeLock.Wait(200);
        }
        catch (ObjectDisposedException) { }
        try
        {
            var w = _writer;
            if (locked && w != null && IsConnected)
            {
                try { w.WriteLine("QUIT"); } catch { }
            }
            DisconnectInternal();
        }
        finally
        {
            if (locked)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<string> SendCommandAsync(string command, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_writer == null || !IsConnected)
                throw new IOException("Dart TUN service pipe is not connected.");
            _pendingReply = tcs;
            await _writer.WriteLineAsync(command).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Force-disconnect on timeout/cancel/IO error so a late server reply can never desync subsequent commands.
            DisconnectInternal();
            throw;
        }
        finally
        {
            if (ReferenceEquals(_pendingReply, tcs))
                _pendingReply = null;
            try { _writeLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void StartReaderLoop(NamedPipeClientStream pipe, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
                while (!token.IsCancellationRequested && pipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line == null) break;

                    if (line.StartsWith("LOG ", StringComparison.Ordinal))
                    {
                        try
                        {
                            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(line[4..]));
                            LogLineReceived?.Invoke(raw);
                        }
                        catch { }
                    }
                    else if (line.StartsWith("EXITED ", StringComparison.Ordinal))
                    {
                        var code = 0;
                        int.TryParse(line[7..].Trim(), out code);
                        _remoteCorePid = 0;
                        RemoteProcessExited?.Invoke(code);
                    }
                    else
                    {
                        var pending = Interlocked.Exchange(ref _pendingReply, null);
                        pending?.TrySetResult(line);
                    }
                }
            }
            catch { }
            finally
            {
                var pending = Interlocked.Exchange(ref _pendingReply, null);
                pending?.TrySetException(new IOException("Dart TUN service disconnected."));
                var hadRunningCore = Interlocked.Exchange(ref _remoteCorePid, 0) > 0;
                if (ReferenceEquals(_pipe, pipe))
                    DisconnectInternal();
                if (hadRunningCore)
                    RemoteProcessExited?.Invoke(-1);
            }
        }, token);
    }

    private void DisconnectInternal()
    {
        _remoteCorePid = 0;
        try { _readerCts?.Cancel(); } catch { }
        try { _readerCts?.Dispose(); } catch { }
        _readerCts = null;
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ShutdownSync();
        try { _lifecycleLock.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
    }
}
