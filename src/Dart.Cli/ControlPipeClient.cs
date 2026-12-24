using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;

namespace Dart.Cli;

internal static partial class ControlPipeClient {
    private const uint TokenQuery = 0x0008;
    private const uint TokenUserClass = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes {
        public nint Sid;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(
        nint tokenHandle, uint tokenInformationClass, nint tokenInformation, uint length, out uint returnLength);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertSidToStringSidW(nint pSid, out nint stringSid);

    public static string ResolveCurrentUserSid() {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            throw new InvalidOperationException("Failed to open current process token.");
        try {
            GetTokenInformation(token, TokenUserClass, 0, 0, out var needed);
            if (needed == 0 || needed > 4096) throw new InvalidOperationException("Failed to size current user SID.");
            var buf = Marshal.AllocHGlobal((int)needed);
            try {
                if (!GetTokenInformation(token, TokenUserClass, buf, needed, out _))
                    throw new InvalidOperationException("Failed to query current user SID.");
                var user = Marshal.PtrToStructure<SidAndAttributes>(buf);
                if (!ConvertSidToStringSidW(user.Sid, out var strPtr) || strPtr == 0)
                    throw new InvalidOperationException("Failed to format current user SID.");
                try {
                    return Marshal.PtrToStringUni(strPtr) ?? "";
                } finally {
                    LocalFree(strPtr);
                }
            } finally {
                Marshal.FreeHGlobal(buf);
            }
        } finally {
            CloseHandle(token);
        }
    }

    public static int GetDefaultRpcTimeoutMs(string? method) => (method?.Trim().ToLowerInvariant()) switch {
        "diagnose_network" or "dns_check" or "test_nodes" or "refresh_subscription" => 35_000,
        "toggle_tun" or "select_node" or "manage_rule" => 20_000,
        "route_explain" => 15_000,
        _ => 10_000
    };

    public static async Task<ControlRpcResponse> SendAsync(
        ControlRpcRequest request, string? customDataDir = null, int connectTimeoutMs = 1500,
        int? rpcTimeoutMs = null, CancellationToken ct = default) {
        string userSid;
        try {
            userSid = ResolveCurrentUserSid();
        } catch (Exception ex) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "sid_error",
                Error = $"Failed to resolve current user SID: {ex.Message}"
            };
        }
        var pipeName = ControlConstants.BuildPipeName(userSid, customDataDir);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try {
            await pipe.ConnectAsync(connectTimeoutMs, ct).ConfigureAwait(false);
        } catch (TimeoutException) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "not_running",
                Error = "Dart Network Control is not running or its CLI/MCP control interface is disabled in Tools -> CLI & MCP."
            };
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "cancelled",
                Error = "Request was cancelled."
            };
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "connect_failed",
                Error = $"Failed to connect to Dart control pipe: {ex.Message}"
            };
        }

        var effectiveTimeoutMs = rpcTimeoutMs is > 0 ? rpcTimeoutMs.Value : GetDefaultRpcTimeoutMs(request.Method);
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        execCts.CancelAfter(effectiveTimeoutMs);
        var execCt = execCts.Token;

        var payload = JsonSerializer.SerializeToUtf8Bytes(request, CliJsonContext.Compact.ControlRpcRequest);
        var framed = new byte[payload.Length + 1];
        payload.CopyTo(framed, 0);
        framed[^1] = (byte)'\n';

        byte[] lineBytes;
        try {
            await pipe.WriteAsync(framed, execCt).ConfigureAwait(false);
            await pipe.FlushAsync(execCt).ConfigureAwait(false);

            var reader = new BoundedByteStreamReader(pipe);
            var (eof, tooLarge, line) = await reader.ReadLineAsync(
                ControlConstants.MaxPipeResponseBytes, execCt, drainOversized: false).ConfigureAwait(false);
            if (tooLarge) {
                return new() {
                    Id = request.Id, Ok = false, ErrorCode = "response_too_large",
                    Error = $"Control pipe response exceeded {ControlConstants.MaxPipeResponseBytes} byte limit."
                };
            }
            if (eof || line.Length == 0) {
                return new() {
                    Id = request.Id, Ok = false, ShuttingDown = true, ErrorCode = "pipe_closed",
                    Error = "Dart control pipe closed unexpectedly."
                };
            }
            lineBytes = line;
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "rpc_timeout",
                Error = $"Timed out after {effectiveTimeoutMs}ms waiting for Dart control pipe response to '{request.Method}'."
            };
        } catch (OperationCanceledException) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "cancelled",
                Error = "Request was cancelled."
            };
        } catch (IOException ex) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "pipe_io_error",
                Error = $"Control pipe I/O failed during '{request.Method}': {ex.Message}"
            };
        }

        try {
            return JsonSerializer.Deserialize(lineBytes, CliJsonContext.Default.ControlRpcResponse)
                ?? new() { Id = request.Id, Ok = false, ErrorCode = "invalid_response", Error = "Empty response from Dart." };
        } catch (JsonException ex) {
            return new() {
                Id = request.Id, Ok = false, ErrorCode = "invalid_response",
                Error = $"Malformed response from Dart: {ex.Message}"
            };
        }
    }
}
