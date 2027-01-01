using System.Net;
using System.Net.Sockets;
using HVLab.Models;
using static HVLab.Services.PowerShellRunner;

namespace HVLab.Services;

public class NatService(IPowerShellRunner ps, IHyperVWmi? wmi = null) : INatService
{
    private readonly IHyperVWmi _wmi = wmi ?? new Wmi.HyperVWmi();

    /// <summary>NAT networks through WMI (MSFT_NetNat), each matched to the internal switch whose host adapter is in its prefix.</summary>
    public Task<List<NatNetwork>> GetNatNetworksAsync() => Task.Run(_wmi.GetNatNetworks);

    /// <summary>Validates an IPv4 gateway and prefix; returns the normalized address or null.</summary>
    public static string? NormalizeGateway(string? gatewayIP, int prefixLength)
    {
        if (prefixLength is < 8 or > 30) return null;
        return IPAddress.TryParse(gatewayIP?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? ip.ToString()
            : null;
    }

    /// <summary>
    /// Network of a gateway in CIDR form, the address masked by the prefix:
    /// 192.168.1.129/25 → 192.168.1.128/25, 10.0.5.1/16 → 10.0.0.0/16 (not just ".0" on the last byte).
    /// </summary>
    public static string NetworkPrefix(string gatewayIP, int prefixLength)
    {
        var bytes = IPAddress.Parse(gatewayIP).GetAddressBytes();
        var address = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        var mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        var network = address & mask;
        return $"{network >> 24}.{(network >> 16) & 0xFF}.{(network >> 8) & 0xFF}.{network & 0xFF}/{prefixLength}";
    }

    /// <summary>The host's network card on a switch, as Windows names it: "vEthernet (LAB-NAT)".</summary>
    public static string HostCard(string switchName) => $"vEthernet ({switchName})";

    /// <summary>
    /// Gives the host the gateway address on the switch, then creates the NAT. Either both are there at the end, or an
    /// error says why: another address on the card (unless <paramref name="replaceAddress"/>), or a NAT network of the
    /// same subnet already in use. A NAT left without any host address in its subnet serves nobody: it is replaced.
    /// </summary>
    public async Task CreateNatNetworkAsync(string switchName, string natName, string gatewayIP, int prefixLength,
                                            bool replaceAddress = false)
    {
        gatewayIP = NormalizeGateway(gatewayIP, prefixLength)
            ?? throw new ArgumentException(LocalizationService.Instance["SW_ErrInvalidGateway"]);
        var prefix = NetworkPrefix(gatewayIP, prefixLength);
        var script = $$"""
            $switchName   = '{{Esc(switchName)}}'
            $natName      = '{{Esc(natName)}}'
            $gatewayIP    = '{{gatewayIP}}'
            $prefixLength = {{prefixLength}}
            $prefix       = '{{prefix}}'
            $network      = ([ipaddress]'{{prefix.Split('/')[0]}}').Address
            $mask         = ([ipaddress]'{{InputValidator.FormatIpv4(uint.MaxValue << (32 - prefixLength))}}').Address
            $replace      = ${{(replaceAddress ? "true" : "false")}}

            # The card of a switch that was just created can take a moment to show up
            $adapter = $null
            for ($i = 0; $i -lt 30 -and -not $adapter; $i++) {
                if ($i -gt 0) { Start-Sleep -Milliseconds 500 }
                $adapter = Get-NetAdapter | Where-Object { $_.Name -eq "vEthernet ($switchName)" } | Select-Object -First 1
            }
            if (-not $adapter) {
                throw "##Err_NoAdapter|$switchName"
            }
            $index = $adapter.InterfaceIndex

            $addresses = @(Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                           Where-Object { $_.IPAddress -notlike '169.254.*' } | ForEach-Object { $_.IPAddress })
            $hasGateway = $addresses -contains $gatewayIP
            if (-not $hasGateway -and $addresses.Count -gt 0 -and -not $replace) {
                throw "##Err_NatAddress|$switchName|$($addresses -join ', ')|$gatewayIP"
            }

            $existingNat = Get-NetNat | Where-Object { $_.InternalIPInterfaceAddressPrefix -eq $prefix } | Select-Object -First 1
            if ($existingNat) {
                $user = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                        Where-Object { (([ipaddress]$_.IPAddress).Address -band $mask) -eq $network } | Select-Object -First 1
                if ($user) { throw "##Err_NatExists|$($existingNat.Name)|$prefix|$($user.InterfaceAlias)" }
                Remove-NetNat -Name $existingNat.Name -Confirm:$false -ErrorAction Stop
            }

            if (-not $hasGateway) {
                New-NetIPAddress -IPAddress $gatewayIP -PrefixLength $prefixLength -InterfaceIndex $index -ErrorAction Stop | Out-Null
            }
            try {
                New-NetNat -Name $natName -InternalIPInterfaceAddressPrefix $prefix -ErrorAction Stop | Out-Null
            }
            catch {
                # No NAT: the card keeps only the addresses it had, so that trying again starts from the same point
                if (-not $hasGateway) {
                    Remove-NetIPAddress -IPAddress $gatewayIP -InterfaceIndex $index -Confirm:$false -ErrorAction SilentlyContinue
                }
                throw
            }
            # The old addresses go last: a refused NAT never leaves the host without the one it had
            if ($replace) {
                foreach ($address in $addresses | Where-Object { $_ -ne $gatewayIP }) {
                    Remove-NetIPAddress -IPAddress $address -InterfaceIndex $index -Confirm:$false -ErrorAction SilentlyContinue
                }
            }
            """;
        await ps.RunAsync(script);
    }

    public async Task RemoveNatNetworkAsync(string name)
        => await ps.RunAsync(
            $"Remove-NetNat -Name '{Esc(name)}' -Confirm:$false -ErrorAction Stop");

}
