using System.Net.Sockets;
using System.Text;
using Dart.Core.Models;
using Dart.Core.SystemIntegration;

namespace Dart.Tests;

internal static class TestFixtures
{
    internal sealed class NoOpSystemProxyBackend : ISystemProxyBackend
    {
        public ProxyRegistrySnapshot ReadSnapshot() => new();
        public void ApplyProxy(string server, string bypass) { }
        public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) { }
        public void DisableIfServerMatches(string server) { }
    }

    internal static byte[] BuildValidPeStub(byte marker)
    {
        var pe = new byte[512 * 1024];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        pe[0x3C] = 0x80; // e_lfanew = 0x80 (little-endian)
        pe[0x80] = (byte)'P';
        pe[0x81] = (byte)'E';
        pe[0x82] = 0x00;
        pe[0x83] = 0x00;
        pe[0x100] = marker;
        return pe;
    }

    internal static string? FindRepoBinDirectory()
    {
        for (var cur = new DirectoryInfo(AppContext.BaseDirectory); cur != null; cur = cur.Parent)
        {
            if (File.Exists(Path.Combine(cur.FullName, "Dart.sln")))
            {
                var bin = Path.Combine(cur.FullName, "bin");
                return Directory.Exists(bin) ? bin : null;
            }
        }
        return null;
    }

    internal static async Task WriteHttpResponseAndDrainAsync(
        TcpClient client, NetworkStream stream, string statusLine, string contentType, string body,
        CancellationToken ct = default)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var hdr = $"{statusLine}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
        var drain = new byte[256];
        try { while (await stream.ReadAsync(drain, ct) > 0) { } } catch { }
    }
}
