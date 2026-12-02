using System.Buffers;
using System.Buffers.Text;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    private static CancellationTokenSource? _serviceStopCts;
    private static nint _serviceStatusHandle;

    // ==================== WINDOWS SERVICE HOST (NT AUTHORITY\SYSTEM) ====================

    private static int RunAsWindowsService(string ownerSid)
    {
        try
        {
            _serviceOwnerSid = new SecurityIdentifier(ownerSid.Trim()).Value;
        }
        catch
        {
            return 2;
        }

        var namePtr = Marshal.StringToHGlobalUni(ServiceName);
        try
        {
            unsafe
            {
                SERVICE_TABLE_ENTRYW* table = stackalloc SERVICE_TABLE_ENTRYW[2];
                table[0] = new SERVICE_TABLE_ENTRYW
                {
                    lpServiceName = namePtr,
                    lpServiceProc = (nint)(delegate* unmanaged[Stdcall]<uint, nint, void>)&ServiceMainNative
                };
                table[1] = default;

                return StartServiceCtrlDispatcherW((nint)table) ? 0 : Marshal.GetLastWin32Error();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ReportServiceStatus(uint state, uint exitCode = 0, uint checkPoint = 0, uint waitHint = 0)
    {
        var statusHandle = Volatile.Read(ref _serviceStatusHandle);
        if (statusHandle == 0) return;
        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = state == SERVICE_RUNNING ? (SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN) : 0,
            dwWin32ExitCode = exitCode,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = checkPoint,
            dwWaitHint = waitHint
        };
        SetServiceStatus(statusHandle, ref status);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ServiceMainNative(uint dwArgc, nint lpszArgv) => ServiceMain(dwArgc, lpszArgv);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ServiceHandlerExNative(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                ReportServiceStatus(SERVICE_STOP_PENDING, 0, 1, 5000);
                try { Volatile.Read(ref _serviceStopCts)?.Cancel(); } catch { }
                return 0;
            case SERVICE_CONTROL_INTERROGATE:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void ServiceMain(uint dwArgc, nint lpszArgv)
    {
        using var stopCts = new CancellationTokenSource();
        Volatile.Write(ref _serviceStopCts, stopCts);

        nint statusHandle;
        unsafe
        {
            statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, &ServiceHandlerExNative, 0);
        }
        if (statusHandle == 0)
        {
            Volatile.Write(ref _serviceStopCts, null);
            return;
        }
        Volatile.Write(ref _serviceStatusHandle, statusHandle);

        ReportServiceStatus(SERVICE_START_PENDING, 0, 1, 5000);

        uint finalExit = 0;
        try
        {
            var reportedRunning = false;
            RunServicePipeLoopAsync(_serviceOwnerSid, stopCts.Token, () =>
            {
                if (!reportedRunning)
                {
                    reportedRunning = true;
                    ReportServiceStatus(SERVICE_RUNNING);
                }
            }).GetAwaiter().GetResult();
        }
        catch
        {
            finalExit = 1;
        }
        finally
        {
            ReportServiceStatus(SERVICE_STOPPED, finalExit);
            Volatile.Write(ref _serviceStopCts, null);
            Volatile.Write(ref _serviceStatusHandle, 0);
        }
    }

    private static async Task RunServicePipeLoopAsync(string ownerSid, CancellationToken serviceStopToken, Action? onInitialPipeBound = null)
    {
        var pipeName = BuildServicePipeName(ownerSid);
        var jobHandle = CreateKillOnCloseJobObject();
        var procGate = new Lock();
        Process? activeCore = null;
        var servedAnyClient = false;

        async Task StopActiveCoreAsync()
        {
            Process? proc;
            lock (procGate)
            {
                proc = activeCore;
                activeCore = null;
            }
            await TerminateCoreProcessGracefullyAsync(proc).ConfigureAwait(false);
        }

        try
        {
            while (!serviceStopToken.IsCancellationRequested)
            {
                using var server = CreateRestrictedPipeServer(pipeName, ownerSid);
                onInitialPipeBound?.Invoke();
                onInitialPipeBound = null;
                try
                {
                    using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopToken);
                    // On cold start wait up to 20s for the launching GUI; once a GUI session ends,
                    // wait 4s for any fast reconnect before auto-stopping the on-demand service cleanly.
                    acceptCts.CancelAfter(servedAnyClient ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(20));
                    await server.WaitForConnectionAsync(acceptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var clientPid = 0u;
                try { GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid); } catch { }

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopToken);
                if (clientPid > 0)
                {
                    var pidCopy = (int)clientPid;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var p = Process.GetProcessById(pidCopy);
                            await p.WaitForExitAsync(sessionCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                        finally
                        {
                            try { sessionCts.Cancel(); } catch { }
                        }
                    });
                }

                // Identity verification runs inside ServeConnectedClientAsync immediately after reading
                // the first request line (Win32 ImpersonateNamedPipeClient requires >= 1 byte read first).
                var (explicitQuit, authorized) = await ServeConnectedClientAsync(
                    server,
                    expectedAuthToken: null,
                    verifyOwnerSid: ownerSid,
                    jobHandle,
                    procGate,
                    () => { lock (procGate) return activeCore; },
                    p => { lock (procGate) activeCore = p; },
                    StopActiveCoreAsync,
                    sessionCts.Token,
                    pinnedCorePath: ProtectedServiceFletchPath).ConfigureAwait(false);

                try { sessionCts.Cancel(); } catch { }

                if (authorized)
                    servedAnyClient = true;

                await StopActiveCoreAsync().ConfigureAwait(false);
                try { if (server.IsConnected) server.Disconnect(); } catch { }

                if (explicitQuit)
                    break;
            }
        }
        finally
        {
            await StopActiveCoreAsync().ConfigureAwait(false);
            if (jobHandle != 0)
                Win32Native.CloseHandle(jobHandle);
        }
    }

    private static bool VerifyConnectedClientIdentity(NamedPipeServerStream server, string ownerSid)
    {
        var authorized = false;
        try
        {
            server.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent();
                var userSid = id.User?.Value;
                if (string.Equals(userSid, ownerSid, StringComparison.OrdinalIgnoreCase))
                {
                    authorized = true;
                    return;
                }
                var principal = new WindowsPrincipal(id);
                if (principal.IsInRole(WindowsBuiltInRole.Administrator))
                    authorized = true;
            });
        }
        catch
        {
            authorized = false;
        }
        return authorized;
    }

    // ==================== STANDALONE HELPER MODE (FOR ISOLATED TESTS) ====================

    private static int RunStandaloneHelper(string[] args)
    {
        int.TryParse(ReadArgValue(args, "--parent-pid"), out var parentPid);
        var pipeName = ReadArgValue(args, "--pipe");
        var authFile = ReadArgValue(args, "--auth-file");
        var userSidStr = ReadArgValue(args, "--user-sid");

        if (parentPid <= 0 || string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(authFile))
            return 2;

        string expectedToken;
        try { expectedToken = File.ReadAllText(authFile, Encoding.UTF8).Trim(); }
        catch { return 3; }
        finally { try { File.Delete(authFile); } catch { } }

        if (expectedToken.Length < 32)
            return 4;

        try
        {
            return RunStandaloneAsync(parentPid, pipeName, expectedToken, userSidStr).GetAwaiter().GetResult();
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<int> RunStandaloneAsync(int parentPid, string pipeName, string expectedToken, string userSidStr)
    {
        var jobHandle = CreateKillOnCloseJobObject();
        var procGate = new Lock();
        Process? activeCore = null;
        using var shutdownCts = new CancellationTokenSource();

        _ = Task.Run(() =>
        {
            try { using var parent = Process.GetProcessById(parentPid); parent.WaitForExit(); }
            catch { }
            finally { try { shutdownCts.Cancel(); } catch { } }
        });

        async Task StopCoreAsync()
        {
            Process? proc;
            lock (procGate) { proc = activeCore; activeCore = null; }
            await TerminateCoreProcessGracefullyAsync(proc).ConfigureAwait(false);
        }

        try
        {
            using var server = CreateRestrictedPipeServer(pipeName, userSidStr);
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(20));
                await server.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
            }

            await ServeConnectedClientAsync(
                server,
                expectedToken,
                verifyOwnerSid: null,
                jobHandle,
                procGate,
                () => { lock (procGate) return activeCore; },
                p => { lock (procGate) activeCore = p; },
                StopCoreAsync,
                shutdownCts.Token).ConfigureAwait(false);

            return 0;
        }
        finally
        {
            await StopCoreAsync().ConfigureAwait(false);
            if (jobHandle != 0)
                Win32Native.CloseHandle(jobHandle);
        }
    }

    // ==================== SHARED PIPE SERVER ENGINE ====================

    private static readonly string[] AllowedGeoDataSyncFiles =
    [
        AppConstants.FletchGeoDataFileName,
        "fletch.fgd.stage",
        "geoip.dat",
        "geosite.dat",
        "country.mmdb",
        "ASN.mmdb",
        "ASN.mmdb.stage"
    ];

    internal static PipeSecurity BuildRestrictedPipeSecurity(string? ownerSidStr)
    {
        var security = new PipeSecurity();
        SecurityIdentifier? ownerSid = null;
        if (!string.IsNullOrWhiteSpace(ownerSidStr))
        {
            try
            {
                ownerSid = new SecurityIdentifier(ownerSidStr.Trim());
                // Grant least-privilege client pipe access (never WRITE_DAC, WRITE_OWNER, or CREATE_PIPE_INSTANCE).
                security.AddAccessRule(new PipeAccessRule(
                    ownerSid,
                    PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                    AccessControlType.Allow));
            }
            catch { }
        }
        var curSid = WindowsIdentity.GetCurrent().User;
        if (curSid != null && (ownerSid == null || !curSid.Equals(ownerSid)))
        {
            security.AddAccessRule(new PipeAccessRule(
                curSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private static NamedPipeServerStream CreateRestrictedPipeServer(string pipeName, string? ownerSidStr)
    {
        var security = BuildRestrictedPipeSecurity(ownerSidStr);
        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: 8192,
            outBufferSize: 65536,
            security);
    }

    internal static void SyncGeoDataFiles(string sourceCoreDataDir, string targetWorkDir)
    {
        if (string.IsNullOrWhiteSpace(sourceCoreDataDir) || !Directory.Exists(sourceCoreDataDir) || HasReparsePointInPath(sourceCoreDataDir))
            return;

        Directory.CreateDirectory(targetWorkDir);
        foreach (var fileName in AllowedGeoDataSyncFiles)
        {
            var src = Path.Combine(sourceCoreDataDir, fileName);
            if (!File.Exists(src) || HasReparsePointInPath(src))
                continue;

            var dst = Path.Combine(targetWorkDir, fileName);
            if (HasReparsePointInPath(dst))
                continue;

            try
            {
                var srcInfo = new FileInfo(src);
                var needCopy = true;
                if (File.Exists(dst))
                {
                    var dstInfo = new FileInfo(dst);
                    if (dstInfo.Length == srcInfo.Length &&
                        Math.Abs((dstInfo.LastWriteTimeUtc - srcInfo.LastWriteTimeUtc).TotalSeconds) < 1.0)
                    {
                        needCopy = false;
                    }
                }
                if (needCopy)
                {
                    var tmp = FileUtils.UniqueSibling(dst, "sync");
                    try
                    {
                        File.Copy(src, tmp, overwrite: true);
                        File.SetLastWriteTimeUtc(tmp, srcInfo.LastWriteTimeUtc);
                        FileUtils.ReplaceFile(tmp, dst);
                    }
                    finally
                    {
                        FileUtils.TryDelete(tmp);
                    }
                }
            }
            catch { }
        }
    }

    internal static void SyncProtectedWorkDirectory(
        string pinnedCorePath,
        TunHelperStartRequest req,
        string yamlContent,
        IReadOnlyList<string> localProviderFiles,
        out string execWorkDir,
        out string execConfigPath)
    {
        var pinnedDir = Path.GetDirectoryName(Path.GetFullPath(pinnedCorePath))
            ?? throw new InvalidOperationException("Cannot resolve protected service directory.");
        execWorkDir = Path.Combine(pinnedDir, "workdir");
        if (Directory.Exists(execWorkDir) && HasReparsePointInPath(execWorkDir))
            throw new InvalidOperationException("Protected service workdir cannot be a symlink or junction.");

        Directory.CreateDirectory(execWorkDir);
        if (string.Equals(
                Path.GetFullPath(pinnedDir).TrimEnd('\\'),
                Path.GetFullPath(ProtectedServiceDirectory).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
        {
            ApplyProtectedDirectoryAcl(execWorkDir);
        }

        execConfigPath = Path.Combine(execWorkDir, "config.yaml");
        FileUtils.WriteTextAtomic(execConfigPath, yamlContent);

        SyncGeoDataFiles(req.CoreDataDirectory, execWorkDir);

        var srcRootFull = Path.GetFullPath(req.CoreDataDirectory).TrimEnd('\\') + "\\";
        var dstRootFull = Path.GetFullPath(execWorkDir).TrimEnd('\\') + "\\";
        foreach (var relPath in localProviderFiles)
        {
            var safeRel = relPath.Replace('/', Path.DirectorySeparatorChar);
            var srcPath = Path.GetFullPath(Path.Combine(req.CoreDataDirectory, safeRel));
            var dstPath = Path.GetFullPath(Path.Combine(execWorkDir, safeRel));
            if (!srcPath.StartsWith(srcRootFull, StringComparison.OrdinalIgnoreCase) ||
                !dstPath.StartsWith(dstRootFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!File.Exists(srcPath) || HasReparsePointInPath(srcPath) || HasReparsePointInPath(dstPath))
                continue;
            var dstParent = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dstParent))
                Directory.CreateDirectory(dstParent);
            File.Copy(srcPath, dstPath, overwrite: true);
        }
    }

    internal static async Task<(bool ExplicitQuit, bool Authorized)> ServeConnectedClientAsync(
        NamedPipeServerStream server,
        string? expectedAuthToken,
        string? verifyOwnerSid,
        nint jobHandle,
        Lock procGate,
        Func<Process?> getActiveCore,
        Action<Process?> setActiveCore,
        Func<Task> stopCoreAsync,
        CancellationToken cancelToken,
        string? pinnedCorePath = null)
    {
        var writeGate = new SemaphoreSlim(1, 1);
        var sessionClosed = false;
        using var reader = new StreamReader(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

        async Task SendLineAsync(string line)
        {
            if (Volatile.Read(ref sessionClosed)) return;
            try
            {
                await writeGate.WaitAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            try
            {
                if (!Volatile.Read(ref sessionClosed) && server.IsConnected)
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                try { writeGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        try
        {
            if (!string.IsNullOrEmpty(expectedAuthToken))
            {
                var authLine = await reader.ReadLineAsync(cancelToken).ConfigureAwait(false);
                if (authLine == null || !authLine.StartsWith("AUTH ", StringComparison.Ordinal) ||
                    !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(authLine[5..].Trim()),
                        Encoding.UTF8.GetBytes(expectedAuthToken)))
                {
                    await SendLineAsync("ERR Unauthorized").ConfigureAwait(false);
                    return (false, false);
                }
                await SendLineAsync("OK").ConfigureAwait(false);
            }

            var peerVerified = string.IsNullOrEmpty(verifyOwnerSid);
            var explicitQuit = false;
            while (!cancelToken.IsCancellationRequested && server.IsConnected)
            {
                string? cmdLine;
                try
                {
                    cmdLine = await reader.ReadLineAsync(cancelToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
                if (cmdLine == null) break;

                // Win32 ImpersonateNamedPipeClient (used by server.RunAsClient) requires at least 1 byte
                // to have been read from the pipe first; verify strictly BEFORE executing any command.
                if (!peerVerified)
                {
                    if (!VerifyConnectedClientIdentity(server, verifyOwnerSid!))
                    {
                        await SendLineAsync("ERR Unauthorized").ConfigureAwait(false);
                        return (false, false);
                    }
                    peerVerified = true;
                }

                if (cmdLine == "PING")
                {
                    await SendLineAsync("PONG").ConfigureAwait(false);
                }
                else if (cmdLine == "STOP")
                {
                    await stopCoreAsync().ConfigureAwait(false);
                    await SendLineAsync("STOPPED").ConfigureAwait(false);
                    TrimServiceWorkingSet();
                }
                else if (cmdLine == "QUIT")
                {
                    explicitQuit = true;
                    await stopCoreAsync().ConfigureAwait(false);
                    await SendLineAsync("BYE").ConfigureAwait(false);
                    break;
                }
                else if (cmdLine.StartsWith("SYNC_GEODATA ", StringComparison.Ordinal))
                {
                    try
                    {
                        var coreDataDir = Encoding.UTF8.GetString(Convert.FromBase64String(cmdLine[13..].Trim())).Trim();
                        if (!Path.IsPathFullyQualified(coreDataDir) || !Directory.Exists(coreDataDir) || HasReparsePointInPath(coreDataDir))
                        {
                            await SendLineAsync("ERR Invalid GeoData source directory.").ConfigureAwait(false);
                            continue;
                        }
                        if (!string.IsNullOrWhiteSpace(pinnedCorePath))
                        {
                            var pinnedDir = Path.GetDirectoryName(Path.GetFullPath(pinnedCorePath))!;
                            var workDir = Path.Combine(pinnedDir, "workdir");
                            if (!HasReparsePointInPath(workDir))
                                SyncGeoDataFiles(coreDataDir, workDir);
                        }
                        await SendLineAsync("OK").ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await SendLineAsync("ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')).ConfigureAwait(false);
                    }
                }
                else if (cmdLine.StartsWith("START ", StringComparison.Ordinal))
                {
                    try
                    {
                        var jsonBytes = Convert.FromBase64String(cmdLine[6..].Trim());
                        var req = JsonSerializer.Deserialize(jsonBytes, DartJsonContext.Default.TunHelperStartRequest);
                        if (!ValidateStartRequest(req, pinnedCorePath, out var validationError))
                        {
                            await SendLineAsync("ERR " + validationError).ConfigureAwait(false);
                            continue;
                        }

                        await stopCoreAsync().ConfigureAwait(false);

                        // Re-validate immediately after stopping the previous core to eliminate TOCTOU window
                        if (!ValidateStartRequest(req, pinnedCorePath, out validationError))
                        {
                            await SendLineAsync("ERR " + validationError).ConfigureAwait(false);
                            continue;
                        }

                        var cfgInfo = new FileInfo(req!.ConfigYamlPath);
                        if (!cfgInfo.Exists || cfgInfo.Length > 64 * 1024 * 1024 || HasReparsePointInPath(req.ConfigYamlPath))
                        {
                            await SendLineAsync("ERR Core config.yaml not found or invalid.").ConfigureAwait(false);
                            continue;
                        }

                        var yamlText = await File.ReadAllTextAsync(req.ConfigYamlPath, Encoding.UTF8, cancelToken).ConfigureAwait(false);
                        if (!ValidateSafeServiceConfigYaml(yamlText, out var localProviderFiles, out var cfgError))
                        {
                            await SendLineAsync("ERR " + cfgError).ConfigureAwait(false);
                            continue;
                        }

                        var effectiveBinPath = ResolveEffectiveCoreBinaryPath(req, pinnedCorePath);
                        string execWorkDir;
                        string execConfigPath;
                        if (!string.IsNullOrWhiteSpace(pinnedCorePath))
                        {
                            SyncProtectedWorkDirectory(pinnedCorePath, req, yamlText, localProviderFiles, out execWorkDir, out execConfigPath);
                        }
                        else
                        {
                            execWorkDir = Path.GetFullPath(req.CoreDataDirectory);
                            execConfigPath = Path.GetFullPath(req.ConfigYamlPath);
                        }

                        // Release transient config/request buffers immediately so the long-lived async
                        // pipe loop state machine never roots them in Gen2 across idle waits.
                        yamlText = "";
                        localProviderFiles = [];
                        jsonBytes = [];
                        req = null;

                        var psi = new ProcessStartInfo
                        {
                            FileName = effectiveBinPath,
                            WorkingDirectory = execWorkDir,
                            CreateNoWindow = true,
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            StandardOutputEncoding = Encoding.UTF8,
                            StandardErrorEncoding = Encoding.UTF8
                        };
                        var isFletch = string.Equals(Path.GetFileName(effectiveBinPath), AppConstants.FletchBinaryName, StringComparison.OrdinalIgnoreCase);
                        if (isFletch)
                        {
                            psi.RedirectStandardInput = true;
                            psi.ArgumentList.Add("--config");
                            psi.ArgumentList.Add(execConfigPath);
                            psi.ArgumentList.Add("--workdir");
                            psi.ArgumentList.Add(execWorkDir);
                            psi.ArgumentList.Add("--log-format");
                            psi.ArgumentList.Add("json");
                            psi.ArgumentList.Add("--graceful-stdin");
                        }
                        else
                        {
                            psi.ArgumentList.Add("-f");
                            psi.ArgumentList.Add(execConfigPath);
                            psi.ArgumentList.Add("-d");
                            psi.ArgumentList.Add(execWorkDir);
                        }

                        // Strictly scope SAFE_PATHS to the core's isolated workdir (never client-controlled RuntimeDirectory)
                        psi.Environment["SAFE_PATHS"] = execWorkDir;

                        var startedSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                        void ForwardLog(string? raw)
                        {
                            if (string.IsNullOrEmpty(raw) || Volatile.Read(ref sessionClosed)) return;
                            var maxUtf8 = Encoding.UTF8.GetMaxByteCount(raw.Length);
                            var maxB64 = Base64.GetMaxEncodedToUtf8Length(maxUtf8);
                            var rented = ArrayPool<byte>.Shared.Rent(4 + maxB64 + 2);
                            try
                            {
                                "LOG "u8.CopyTo(rented);
                                var utf8Len = Encoding.UTF8.GetBytes(raw.AsSpan(), rented.AsSpan(4));
                                if (Base64.EncodeToUtf8InPlace(rented.AsSpan(4), utf8Len, out var b64Len) != OperationStatus.Done)
                                    return;
                                rented[4 + b64Len] = (byte)'\r';
                                rented[4 + b64Len + 1] = (byte)'\n';
                                var totalLen = 4 + b64Len + 2;

                                var locked = false;
                                try
                                {
                                    writeGate.Wait();
                                    locked = true;
                                    if (!Volatile.Read(ref sessionClosed) && server.IsConnected)
                                        server.Write(rented, 0, totalLen);
                                }
                                catch { }
                                finally
                                {
                                    if (locked)
                                    {
                                        try { writeGate.Release(); } catch (ObjectDisposedException) { }
                                    }
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                            }
                        }

                        proc.OutputDataReceived += (_, e) => ForwardLog(e.Data);
                        proc.ErrorDataReceived += (_, e) => ForwardLog(e.Data);
                        proc.Exited += (_, _) =>
                        {
                            var code = 0;
                            try { code = proc.ExitCode; } catch { }
                            var wasCurrent = false;
                            lock (procGate)
                            {
                                if (ReferenceEquals(getActiveCore(), proc))
                                {
                                    setActiveCore(null);
                                    wasCurrent = true;
                                }
                            }
                            if (wasCurrent)
                            {
                                try { proc.Dispose(); } catch { }
                                _ = Task.Run(async () =>
                                {
                                    try { await startedSent.Task.ConfigureAwait(false); } catch { }
                                    await SendLineAsync($"EXITED {code}").ConfigureAwait(false);
                                });
                            }
                        };

                        if (!proc.Start())
                        {
                            proc.Dispose();
                            await SendLineAsync("ERR Failed to spawn core process.").ConfigureAwait(false);
                            continue;
                        }

                        if (jobHandle != 0)
                        {
                            try { Win32Native.AssignProcessToJobObject(jobHandle, proc.Handle); } catch { }
                        }

                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();

                        var immediateExit = false;
                        var immediateExitCode = 0;
                        var pid = 0;
                        lock (procGate)
                        {
                            if (proc.HasExited)
                            {
                                immediateExit = true;
                                try { immediateExitCode = proc.ExitCode; } catch { }
                            }
                            else
                            {
                                pid = proc.Id;
                                setActiveCore(proc);
                            }
                        }

                        if (immediateExit)
                        {
                            try { proc.Dispose(); } catch { }
                            await SendLineAsync($"ERR Core exited immediately (code {immediateExitCode}).").ConfigureAwait(false);
                            continue;
                        }

                        await SendLineAsync($"STARTED {pid}").ConfigureAwait(false);
                        startedSent.TrySetResult();
                        TrimServiceWorkingSet();
                    }
                    catch (Exception ex)
                    {
                        await SendLineAsync("ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')).ConfigureAwait(false);
                    }
                }
            }

            return (explicitQuit, peerVerified);
        }
        finally
        {
            Volatile.Write(ref sessionClosed, true);
        }
    }

    private static void TrimServiceWorkingSet()
    {
        _ = Task.Run(() =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                Win32Native.SetProcessWorkingSetSize(Win32Native.GetCurrentProcess(), -1, -1);
            }
            catch { }
        });
    }

    internal static async Task TerminateCoreProcessGracefullyAsync(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                // Request graceful shutdown via stdin pipe (Fletch --graceful-stdin) so WintunEndSession,
                // route removal, and WintunCloseAdapter complete cleanly before process exit.
                if (proc.StartInfo.RedirectStandardInput)
                {
                    try
                    {
                        await proc.StandardInput.WriteLineAsync("QUIT").ConfigureAwait(false);
                        await proc.StandardInput.FlushAsync().ConfigureAwait(false);
                    }
                    catch { }
                    try { proc.StandardInput.Close(); } catch { }

                    using var graceCts = new CancellationTokenSource(2000);
                    try { await proc.WaitForExitAsync(graceCts.Token).ConfigureAwait(false); } catch { }
                }

                if (!proc.HasExited)
                {
                    proc.Kill();
                    using var killCts = new CancellationTokenSource(4000);
                    try { await proc.WaitForExitAsync(killCts.Token).ConfigureAwait(false); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    private static nint CreateKillOnCloseJobObject()
    {
        try
        {
            var job = Win32Native.CreateJobObjectW(0, null);
            if (job == 0) return 0;
            var info = new Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new Win32Native.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = Win32Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            if (!Win32Native.SetInformationJobObject(
                    job,
                    Win32Native.JobObjectExtendedLimitInformation,
                    ref info,
                    (uint)Unsafe.SizeOf<Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                Win32Native.CloseHandle(job);
                return 0;
            }
            return job;
        }
        catch
        {
            return 0;
        }
    }
}
