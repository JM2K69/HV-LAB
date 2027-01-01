using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HVLab.Services;

/// <summary>How this PC reaches its own network: the connections that have a gateway (Ethernet, Wi-Fi, VPN).</summary>
public static class HostNetwork
{
    /// <summary>A resolver that answers from any network: last choice, or when the host's own ones no longer do.</summary>
    public const string PublicDns = "1.1.1.1";

    private static IEnumerable<IPInterfaceProperties> Connections()
        => NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => IsUsable(g.Address)));

    private static bool IsUsable(IPAddress a)
        => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any)
           && !a.ToString().StartsWith("169.254.", StringComparison.Ordinal);

    /// <summary>IPv4 addresses the other PCs reach this one on.</summary>
    public static IReadOnlyList<string> Addresses()
        => Connections().SelectMany(p => p.UnicastAddresses).Where(u => IsUsable(u.Address)).Select(u => u.Address.ToString()).Distinct().ToList();

    /// <summary>IPv4 DNS servers of this PC, without a resolver running on the PC itself (127.0.0.1).</summary>
    public static IReadOnlyList<string> DnsServers()
        => Connections().SelectMany(p => p.DnsAddresses).Where(IsUsable).Select(a => a.ToString()).Distinct().ToList();

    /// <summary>Whether a TCP port answers within 3 seconds.</summary>
    public static async Task<bool> ReachesAsync(string address, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try { await client.ConnectAsync(address, port, limit.Token); return true; }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }
}
