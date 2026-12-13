using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace MonoLauncher.Core.Network;

public sealed record LanServer(string Address, int Port, string Motd, DateTimeOffset SeenAt)
{
    public string Endpoint => $"{Address}:{Port}";
    public string Display => string.IsNullOrWhiteSpace(Motd) ? Endpoint : $"{Motd}  ({Endpoint})";
}

/// <summary>
/// Listens for the vanilla LAN broadcast on 224.0.2.60:4445 ("[MOTD]...[/MOTD][AD]port[/AD]").
/// Read-only: it joins the multicast group and never sends probes, exactly like the vanilla client.
/// </summary>
public sealed class LanDiscovery
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.2.60");
    private const int Port = 4445;

    public async Task<IReadOnlyList<LanServer>> DiscoverAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var (servers, _) = await DiscoverWithErrorAsync(duration, ct).ConfigureAwait(false);
        return servers;
    }

    /// <summary>
    /// Same scan but also reports why it produced nothing. Callers can then tell the user
    /// "port 4445 is busy" instead of the misleading "no room found, ask your friend to open LAN".
    /// </summary>
    public async Task<(IReadOnlyList<LanServer> Servers, string? Error)> DiscoverWithErrorAsync(
        TimeSpan duration, CancellationToken ct = default)
    {
        var found = new Dictionary<string, LanServer>(StringComparer.OrdinalIgnoreCase);
        using var client = new UdpClient();
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            client.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
            client.JoinMulticastGroup(Group);
        }
        catch (Exception ex)
        {
            // Report the real reason: another launcher may be holding 4445, or the adapter does
            // not support multicast. Saying "nothing found" sent users down the wrong path.
            var reason = ex is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"UDP {Port} 端口被占用（可能另一个启动器正在扫描），请关掉后重试"
                : $"无法监听 LAN 广播（{ex.Message}），可能是网卡不支持组播";
            return (Array.Empty<LanServer>(), reason);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(duration);
        var buffer = new byte[2048];
        try
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var text = Encoding.UTF8.GetString(result.Buffer);
                var motd = Regex.Match(text, @"\[MOTD\](.*?)\[/MOTD\]", RegexOptions.Singleline).Groups[1].Value;
                var ad = Regex.Match(text, @"\[AD\](.*?)\[/AD\]", RegexOptions.Singleline).Groups[1].Value;
                if (!int.TryParse(ad.Trim(), out var port)) continue;
                var address = result.RemoteEndPoint.Address.ToString();
                var server = new LanServer(address, port, motd.Trim(), DateTimeOffset.Now);
                found[server.Endpoint] = server;
            }
        }
        finally
        {
            try { client.DropMulticastGroup(Group); } catch { }
        }

        return (found.Values.OrderBy(s => s.Motd).ToList(), null);
    }
}
