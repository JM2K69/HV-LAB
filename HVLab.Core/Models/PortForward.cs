namespace HVLab.Models;

/// <summary>A TCP port of this PC redirected to an address and port inside a lab.</summary>
/// <param name="ListenAddress">Address of this PC that listens: 0.0.0.0 or * for all of them.</param>
public sealed record PortForward(string ListenAddress, int ListenPort, string TargetAddress, int TargetPort)
{
    public bool ListensEverywhere => ListenAddress is "0.0.0.0" or "*";
}

/// <summary>A redirection as the NAT tab lists it: what to type, and where it leads.</summary>
/// <param name="Address">What to open from another PC: 192.168.1.20:8080.</param>
/// <param name="Target">The VM behind it: 192.168.100.20:80, with the VM name when it is known.</param>
public sealed record PortForwardRow(PortForward Forward, string Address, string Target);

/// <summary>A VM whose IPv4 address is known, offered as the target of a redirection.</summary>
public sealed record ForwardTarget(string VmName, string IpAddress)
{
    public string Label => $"{VmName} ({IpAddress})";
}
