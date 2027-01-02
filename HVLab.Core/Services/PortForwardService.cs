using System.Net.NetworkInformation;
using HVLab.Models;
using Microsoft.Win32;
using static HVLab.Services.LocalizationService;

namespace HVLab.Services;

/// <summary>
/// TCP ports of this PC redirected into a lab with the port proxy of Windows (netsh interface portproxy), which really
/// listens on the port: it answers from this PC and from the others, on any switch (NAT, connection sharing, host only),
/// and stays after a restart. A mapping of the NAT itself would need a NAT network and a default route in the VM.
/// </summary>
public class PortForwardService(IPowerShellRunner ps) : IPortForwardService
{
    /// <summary>Where Windows keeps the redirections: value "0.0.0.0/8080" = "192.168.100.20/80".</summary>
    private const string RegistryKey = @"SYSTEM\CurrentControlSet\Services\PortProxy\v4tov4\tcp";

    /// <summary>The redirections of this PC, and its listening TCP ports (replaced by the tests).</summary>
    public Func<IEnumerable<KeyValuePair<string, string>>> ReadEntries { get; init; } = ReadRegistry;
    public Func<IEnumerable<int>> ListeningPorts { get; init; } =
        () => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port);

    /// <summary>Where Windows keeps its firewall rules: value "name" = "v2.33|Action=Allow|Active=TRUE|…".</summary>
    private const string FirewallKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    /// <summary>The firewall rule of that name, null when there is none (replaced by the tests).</summary>
    public Func<string, string?> ReadFirewallRule { get; init; } = name =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(FirewallKey);
        return key?.GetValue(name) as string;
    };

    private static List<KeyValuePair<string, string>> ReadRegistry()
    {
        using var key = Registry.LocalMachine.OpenSubKey(RegistryKey);
        return key is null ? [] : key.GetValueNames().Select(n => KeyValuePair.Create(n, key.GetValue(n) as string ?? "")).ToList();
    }

    public Task<List<PortForward>> GetAllAsync() => Task.Run(()
        => ReadEntries().Select(e => Parse(e.Key, e.Value)).OfType<PortForward>().OrderBy(f => f.ListenPort).ToList());

    /// <summary>"0.0.0.0/8080" and "192.168.100.20/80" → a redirection; null when it is not one.</summary>
    internal static PortForward? Parse(string listen, string target)
    {
        var (from, to) = (listen.Split('/'), target.Split('/'));
        return from.Length == 2 && to.Length == 2 && int.TryParse(from[1], out var fromPort) && int.TryParse(to[1], out var toPort)
            ? new PortForward(from[0], fromPort, to[0], toPort) : null;
    }

    /// <summary>The firewall rule of a port: found again by name to remove it with its redirection.</summary>
    internal static string RuleName(int port) => $"HVLAB-PORTPROXY-{port}";

    public async Task AddAsync(int listenPort, string targetAddress, int targetPort, bool openFirewall)
    {
        if (InputValidator.ParseIpv4(targetAddress) is not { } ip) throw new ArgumentException(T("PF_ErrAddress"));
        if (listenPort is < 1 or > 65535 || targetPort is < 1 or > 65535) throw new ArgumentException(T("PF_ErrPort"));
        if (await WhyNotAsync(listenPort) is { } why) throw new InvalidOperationException(why);

        var target = InputValidator.FormatIpv4(ip);
        await ps.RunAsync($$"""
            $port = {{listenPort}}
            if ((Get-Service iphlpsvc -ErrorAction Stop).Status -ne 'Running') { Start-Service iphlpsvc -ErrorAction Stop }
            $out = netsh.exe interface portproxy add v4tov4 listenaddress=0.0.0.0 listenport=$port connectaddress={{target}} connectport={{targetPort}}
            if ($LASTEXITCODE -ne 0) { throw "##Err_PortProxy|$(($out -join ' ').Trim())" }
            try {
                # netsh accepts a port that Windows then cannot open (reserved for Hyper-V, taken meanwhile)
                $listening = $false
                for ($i = 0; $i -lt 20 -and -not $listening; $i++) {
                    Start-Sleep -Milliseconds 250
                    $listening = [bool](Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
                }
                if (-not $listening) { throw "##Err_PortNotOpen|$port" }
                if (${{(openFirewall ? "true" : "false")}}) {
                    Remove-NetFirewallRule -Name '{{RuleName(listenPort)}}' -ErrorAction SilentlyContinue
                    New-NetFirewallRule -Name '{{RuleName(listenPort)}}' -DisplayName 'HV-LAB : {{listenPort}} > {{target}}:{{targetPort}}' -Group 'HV-LAB' `
                                        -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port -ErrorAction Stop | Out-Null
                }
            }
            catch {
                netsh.exe interface portproxy delete v4tov4 listenaddress=0.0.0.0 listenport=$port | Out-Null
                throw
            }
            """);
    }

    public async Task<string?> WhyNotAsync(int listenPort)
        => (await GetAllAsync()).FirstOrDefault(f => f.ListenPort == listenPort) is { } existing
               ? T("PF_ErrExists", listenPort, $"{existing.TargetAddress}:{existing.TargetPort}")
         : await Task.Run(() => ListeningPorts().Contains(listenPort)) ? T("PF_ErrInUse", listenPort) : null;

    public Task<bool> IsOpenAsync(int listenPort)
        => Task.Run(() => ReadFirewallRule(RuleName(listenPort))?.Contains("|Active=TRUE|", StringComparison.OrdinalIgnoreCase) == true);

    public async Task RemoveAsync(PortForward forward)
        => await ps.RunAsync($$"""
            $out = netsh.exe interface portproxy delete v4tov4 listenaddress='{{PowerShellRunner.Esc(forward.ListenAddress)}}' listenport={{forward.ListenPort}}
            if ($LASTEXITCODE -ne 0) { throw "##Err_PortProxy|$(($out -join ' ').Trim())" }
            Remove-NetFirewallRule -Name '{{RuleName(forward.ListenPort)}}' -ErrorAction SilentlyContinue
            """);
}
