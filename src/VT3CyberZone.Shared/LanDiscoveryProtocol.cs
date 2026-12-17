using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace VT3CyberZone.Shared.Lan;

internal static class LanDiscoveryProtocol
{
    public const int DefaultServerPort = 5121;
    public const int DiscoveryUdpPort = 51220;
    public const string DiscoverMagic = "VT3_CYBERZONE_DISCOVER_V1";
    public const string AnnounceMagic = "VT3_CYBERZONE_SERVER_V1";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

internal sealed record LanDiscoverRequest(
    string Magic,
    string RequesterHost,
    int ProtocolVersion = 1);

internal sealed record LanServerAnnouncement(
    string Magic,
    string ServerUrl,
    int Port,
    string HostName,
    List<string> CandidateUrls);

internal static class LanNetworkHelper
{
    private static readonly string[] VirtualAdapterKeywords =
    [
        "vethernet",
        "wsl",
        "hyper-v",
        "vmware",
        "virtualbox",
        "vbox",
        "npcap",
        "docker",
        "loopback",
        "bluetooth",
        "pseudo",
        "tap-windows",
        "wintun",
        "zerotier",
        "tailscale",
        "radmin",
        "hamachi"
    ];

    public sealed record LocalIpv4Interface(
        IPAddress Address,
        IPAddress SubnetMask,
        IPAddress BroadcastAddress,
        bool IsPreferredPhysical,
        bool HasGateway,
        bool IsWifi);

    public static List<LocalIpv4Interface> GetActiveIpv4Interfaces()
    {
        var results = new List<LocalIpv4Interface>();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up
                    || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties ipProps;
                try
                {
                    ipProps = ni.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                bool hasGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.Any.Equals(g.Address));

                bool isVirtual = IsLikelyVirtualAdapter(ni);
                bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool isPreferredPhysical = !isVirtual
                    && (isWifi || ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet);

                foreach (var unicast in ipProps.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork
                        || IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    var bytes = unicast.Address.GetAddressBytes();
                    // Bỏ qua địa chỉ APIPA (169.254.x.x)
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    var mask = unicast.IPv4Mask ?? IPAddress.Parse("255.255.255.0");
                    var broadcast = ComputeBroadcastAddress(unicast.Address, mask);

                    results.Add(new LocalIpv4Interface(
                        unicast.Address,
                        mask,
                        broadcast,
                        isPreferredPhysical,
                        hasGateway,
                        isWifi));
                }
            }
        }
        catch
        {
            // Bỏ qua lỗi đọc card mạng
        }

        return results
            .OrderByDescending(x => x.IsPreferredPhysical)
            .ThenByDescending(x => x.HasGateway)
            .ThenByDescending(x => x.IsWifi)
            .ToList();
    }

    public static List<string> GetOrderedServerUrls(int port, IPAddress? requesterAddress = null)
    {
        var interfaces = GetActiveIpv4Interfaces();
        var orderedIps = new List<IPAddress>();

        if (requesterAddress is not null && requesterAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            foreach (var iface in interfaces)
            {
                if (IsSameSubnet(iface.Address, requesterAddress, iface.SubnetMask))
                {
                    orderedIps.Add(iface.Address);
                }
            }
        }

        foreach (var iface in interfaces)
        {
            if (!orderedIps.Contains(iface.Address))
            {
                orderedIps.Add(iface.Address);
            }
        }

        var urls = orderedIps
            .Select(ip => $"http://{ip}:{port}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (urls.Count == 0)
        {
            urls.Add($"http://127.0.0.1:{port}");
        }

        return urls;
    }

    public static string GetPrimaryDisplayLanUrl(int port)
    {
        return GetOrderedServerUrls(port).First();
    }

    public static bool IsLocalAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IPAddress.TryParse(uri.Host, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
                return true;

            return GetActiveIpv4Interfaces().Any(x => x.Address.Equals(ip));
        }

        return false;
    }

    private static bool IsLikelyVirtualAdapter(NetworkInterface ni)
    {
        var combined = $"{ni.Name} {ni.Description}".ToLowerInvariant();
        return VirtualAdapterKeywords.Any(combined.Contains);
    }

    private static bool IsSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        var aBytes = a.GetAddressBytes();
        var bBytes = b.GetAddressBytes();
        var mBytes = mask.GetAddressBytes();
        if (aBytes.Length != 4 || bBytes.Length != 4 || mBytes.Length != 4)
            return false;

        for (int i = 0; i < 4; i++)
        {
            if ((aBytes[i] & mBytes[i]) != (bBytes[i] & mBytes[i]))
                return false;
        }

        return true;
    }

    private static IPAddress ComputeBroadcastAddress(IPAddress address, IPAddress subnetMask)
    {
        var ipBytes = address.GetAddressBytes();
        var maskBytes = subnetMask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4)
            return IPAddress.Broadcast;

        var broadcastBytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
        }

        return new IPAddress(broadcastBytes);
    }
}
