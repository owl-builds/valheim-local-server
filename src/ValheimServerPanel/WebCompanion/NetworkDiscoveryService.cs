using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ValheimServerPanel.WebCompanion;

public sealed class NetworkDiscoveryService
{
    private static readonly string[] ExcludedLanKeywords =
    {
        "zerotier", "vethernet", "hyper-v", "vmware", "virtualbox",
        "wsl", "docker", "tailscale", "wireguard", "hamachi",
        "radmin", "bluetooth", "npcap", "loopback", "tap-windows"
    };

    private readonly object _lock = new();
    private DateTime _cachedAtUtc = DateTime.MinValue;
    private (string ZeroTierIp, string ZeroTierName, string LanIp) _cached = (string.Empty, string.Empty, string.Empty);

    public PublicNetworkInfo GetNetworkInfo(int serverPort, int webPort)
    {
        var snapshot = GetSnapshot();
        var recommended = !string.IsNullOrEmpty(snapshot.ZeroTierIp)
            ? snapshot.ZeroTierIp
            : !string.IsNullOrEmpty(snapshot.LanIp)
                ? snapshot.LanIp
                : "127.0.0.1";

        return new PublicNetworkInfo
        {
            ZeroTierIp = snapshot.ZeroTierIp,
            ZeroTierInterfaceName = snapshot.ZeroTierName,
            LanIp = snapshot.LanIp,
            RecommendedConnectHost = recommended,
            ConnectAddress = $"{recommended}:{serverPort}",
            WebUrlZeroTier = !string.IsNullOrEmpty(snapshot.ZeroTierIp) ? $"http://{snapshot.ZeroTierIp}:{webPort}" : string.Empty,
            WebUrlLan = !string.IsNullOrEmpty(snapshot.LanIp) ? $"http://{snapshot.LanIp}:{webPort}" : string.Empty
        };
    }

    public List<IPAddress> GetAutoBindAddresses()
    {
        var result = new List<IPAddress> { IPAddress.Loopback };
        var seen = new HashSet<string>(StringComparer.Ordinal) { "127.0.0.1" };

        var snapshot = GetSnapshot();
        foreach (var raw in new[] { snapshot.ZeroTierIp, snapshot.LanIp })
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (IPAddress.TryParse(raw, out var ip) && IsPrivateOrCgnatIpv4(ip) && seen.Add(ip.ToString()))
            {
                result.Add(ip);
            }
        }

        return result;
    }

    private (string ZeroTierIp, string ZeroTierName, string LanIp) GetSnapshot()
    {
        lock (_lock)
        {
            if (DateTime.UtcNow - _cachedAtUtc < TimeSpan.FromSeconds(30))
            {
                return _cached;
            }

            _cached = Discover();
            _cachedAtUtc = DateTime.UtcNow;
            return _cached;
        }
    }

    private static (string ZeroTierIp, string ZeroTierName, string LanIp) Discover()
    {
        string ztIp = string.Empty;
        string ztName = string.Empty;
        int ztScore = int.MinValue;

        string lanIp = string.Empty;
        int lanScore = int.MinValue;

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                IPInterfaceProperties props;
                try
                {
                    props = ni.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                var combined = $"{ni.Name} {ni.Description}";
                bool isZeroTier = combined.Contains("zerotier", StringComparison.OrdinalIgnoreCase);

                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                foreach (var unicast in props.UnicastAddresses)
                {
                    var addr = unicast.Address;
                    if (addr.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var ipStr = addr.ToString();
                    if (ipStr.StartsWith("127.", StringComparison.Ordinal) ||
                        ipStr.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (isZeroTier)
                    {
                        int score = IsPrivateOrCgnatIpv4(addr) ? 100 : 50;
                        if (score > ztScore)
                        {
                            ztScore = score;
                            ztIp = ipStr;
                            ztName = ni.Name;
                        }
                        continue;
                    }

                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    if (ExcludedLanKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    int currentScore = 0;
                    if (hasGateway) currentScore += 100;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) currentScore += 20;
                    else if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) currentScore += 10;
                    if (IsPrivateOrCgnatIpv4(addr)) currentScore += 5;

                    if (currentScore > lanScore)
                    {
                        lanScore = currentScore;
                        lanIp = ipStr;
                    }
                }
            }
        }
        catch
        {
            // При ошибке Win32 IP Helper API переходим к фолбэку через UDP-сокет
        }

        if (string.IsNullOrEmpty(lanIp))
        {
            lanIp = TryGetOutboundLanIp();
        }

        return (ztIp, ztName, lanIp);
    }

    private static string TryGetOutboundLanIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint ep && IsPrivateOrCgnatIpv4(ep.Address))
            {
                return ep.Address.ToString();
            }
        }
        catch
        {
            // Игнорируем отсутствие маршрута по умолчанию
        }

        return string.Empty;
    }

    public static bool IsPrivateOrCgnatIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;
        return false;
    }
}
