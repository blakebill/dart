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

public static partial class ElevatedTunHelperServer
{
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

        _pinnedServiceMain = ServiceMain;
        var namePtr = Marshal.StringToHGlobalUni(ServiceName);
        var tableSize = Marshal.SizeOf<SERVICE_TABLE_ENTRYW>() * 2;
        var tablePtr = Marshal.AllocHGlobal(tableSize);
        try
        {
            var entry0 = new SERVICE_TABLE_ENTRYW
            {
                lpServiceName = namePtr,
                lpServiceProc = Marshal.GetFunctionPointerForDelegate(_pinnedServiceMain)
            };
            var entry1 = new SERVICE_TABLE_ENTRYW
            {
                lpServiceName = 0,
                lpServiceProc = 0
            };
            Marshal.StructureToPtr(entry0, tablePtr, false);
            Marshal.StructureToPtr(entry1, tablePtr + Marshal.SizeOf<SERVICE_TABLE_ENTRYW>(), false);

            return StartServiceCtrlDispatcherW(tablePtr) ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            Marshal.FreeHGlobal(tablePtr);
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ServiceMain(uint dwArgc, nint lpszArgv)
    {
        using var stopCts = new CancellationTokenSource();
        nint statusHandle = 0;

        void ReportStatus(uint state, uint exitCode = 0, uint checkPoint = 0, uint waitHint = 0)
        {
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

        _pinnedHandlerEx = (control, _, _, _) =>
        {
            switch (control)
            {
                case SERVICE_CONTROL_STOP:
                case SERVICE_CONTROL_SHUTDOWN:
                    ReportStatus(SERVICE_STOP_PENDING, 0, 1, 5000);
                    try { stopCts.Cancel(); } catch { }
                    return 0;
                case SERVICE_CONTROL_INTERROGATE:
                    return 0;
                default:
                    return 120; // ERROR_CALL_NOT_IMPLEMENTED
            }
        };

        statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, _pinnedHandlerEx, 0);
        if (statusHandle == 0)
            return;

        ReportStatus(SERVICE_START_PENDING, 0, 1, 5000);

        uint finalExit = 0;
        try
        {
            ReportStatus(SERVICE_RUNNING);
            RunServicePipeLoopAsync(_serviceOwnerSid, stopCts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            finalExit = 1;
        }
        finally
        {
            ReportStatus(SERVICE_STOPPED, finalExit);
        }
    }

    private static async Task RunServicePipeLoopAsync(string ownerSid, CancellationToken serviceStopToken)
    {
        var pipeName = BuildServicePipeName(ownerSid);
        var jobHandle = CreateKillOnCloseJobObject();
        var procGate = new Lock();
        Process? activeMihomo = null;
        var servedAnyClient = false;

        async Task StopActiveMihomoAsync()
        {
            Process? proc;
            lock (procGate)
            {
                proc = activeMihomo;
                activeMihomo = null;
            }
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        using var cts = new CancellationTokenSource(4000);
                        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch { }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }

        try
        {
            while (!serviceStopToken.IsCancellationRequested)
            {
                using var server = CreateRestrictedPipeServer(pipeName, ownerSid);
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
                    () => { lock (procGate) return activeMihomo; },
                    p => { lock (procGate) activeMihomo = p; },
                    StopActiveMihomoAsync,
                    sessionCts.Token,
                    pinnedMihomoPath: ProtectedServiceMihomoPath).ConfigureAwait(false);

                try { sessionCts.Cancel(); } catch { }

                if (authorized)
                    servedAnyClient = true;

                await StopActiveMihomoAsync().ConfigureAwait(false);
                try { if (server.IsConnected) server.Disconnect(); } catch { }

                if (explicitQuit)
                    break;
            }
        }
        finally
        {
            await StopActiveMihomoAsync().ConfigureAwait(false);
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
        Process? activeMihomo = null;
        using var shutdownCts = new CancellationTokenSource();

        _ = Task.Run(() =>
        {
            try { using var parent = Process.GetProcessById(parentPid); parent.WaitForExit(); }
            catch { }
            finally { try { shutdownCts.Cancel(); } catch { } }
        });

        async Task StopMihomoAsync()
        {
            Process? proc;
            lock (procGate) { proc = activeMihomo; activeMihomo = null; }
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        using var cts = new CancellationTokenSource(4000);
                        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch { }
                finally { try { proc.Dispose(); } catch { } }
            }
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
                () => { lock (procGate) return activeMihomo; },
                p => { lock (procGate) activeMihomo = p; },
                StopMihomoAsync,
                shutdownCts.Token).ConfigureAwait(false);

            return 0;
        }
        finally
        {
            await StopMihomoAsync().ConfigureAwait(false);
            if (jobHandle != 0)
                Win32Native.CloseHandle(jobHandle);
        }
    }

    // ==================== SHARED PIPE SERVER ENGINE ====================

    private static NamedPipeServerStream CreateRestrictedPipeServer(string pipeName, string? ownerSidStr)
    {
        var security = new PipeSecurity();
        if (!string.IsNullOrWhiteSpace(ownerSidStr))
        {
            try
            {
                security.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(ownerSidStr),
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
            catch { }
        }
        var curSid = WindowsIdentity.GetCurrent().User;
        if (curSid != null)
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

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 8192,
            outBufferSize: 65536,
            security);
    }

    internal static async Task<(bool ExplicitQuit, bool Authorized)> ServeConnectedClientAsync(
        NamedPipeServerStream server,
        string? expectedAuthToken,
        string? verifyOwnerSid,
        nint jobHandle,
        Lock procGate,
        Func<Process?> getActiveMihomo,
        Action<Process?> setActiveMihomo,
        Func<Task> stopMihomoAsync,
        CancellationToken cancelToken,
        string? pinnedMihomoPath = null)
    {
        using var writeGate = new SemaphoreSlim(1, 1);
        using var reader = new StreamReader(server, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

        async Task SendLineAsync(string line)
        {
            await writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (server.IsConnected)
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                writeGate.Release();
            }
        }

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
                await stopMihomoAsync().ConfigureAwait(false);
                await SendLineAsync("STOPPED").ConfigureAwait(false);
            }
            else if (cmdLine == "QUIT")
            {
                explicitQuit = true;
                await stopMihomoAsync().ConfigureAwait(false);
                await SendLineAsync("BYE").ConfigureAwait(false);
                break;
            }
            else if (cmdLine.StartsWith("START ", StringComparison.Ordinal))
            {
                try
                {
                    var jsonBytes = Convert.FromBase64String(cmdLine[6..].Trim());
                    var req = JsonSerializer.Deserialize(jsonBytes, DartJsonContext.Default.TunHelperStartRequest);
                    if (!ValidateStartRequest(req, pinnedMihomoPath, out var validationError))
                    {
                        await SendLineAsync("ERR " + validationError).ConfigureAwait(false);
                        continue;
                    }

                    await stopMihomoAsync().ConfigureAwait(false);

                    var effectiveBinPath = string.IsNullOrWhiteSpace(pinnedMihomoPath)
                        ? req!.BinPath
                        : Path.GetFullPath(pinnedMihomoPath);

                    var psi = new ProcessStartInfo
                    {
                        FileName = effectiveBinPath,
                        WorkingDirectory = req!.MihomoDirectory,
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    psi.ArgumentList.Add("-f");
                    psi.ArgumentList.Add(req.ConfigYamlPath);
                    psi.ArgumentList.Add("-d");
                    psi.ArgumentList.Add(req.MihomoDirectory);

                    var uiRoot = Path.Combine(req.RuntimeDirectory, "ui");
                    var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
                    psi.Environment["SAFE_PATHS"] = string.IsNullOrWhiteSpace(existingSafe)
                        ? $"{req.RuntimeDirectory};{uiRoot}"
                        : $"{existingSafe};{req.RuntimeDirectory};{uiRoot}";

                    var startedSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    void ForwardLog(string? raw)
                    {
                        if (string.IsNullOrEmpty(raw)) return;
                        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
                        _ = SendLineAsync("LOG " + b64);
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
                            if (ReferenceEquals(getActiveMihomo(), proc))
                            {
                                setActiveMihomo(null);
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
                        await SendLineAsync("ERR Failed to spawn mihomo.exe.").ConfigureAwait(false);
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
                            setActiveMihomo(proc);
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
                }
                catch (Exception ex)
                {
                    await SendLineAsync("ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ')).ConfigureAwait(false);
                }
            }
        }

        return (explicitQuit, peerVerified);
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
                    (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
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
