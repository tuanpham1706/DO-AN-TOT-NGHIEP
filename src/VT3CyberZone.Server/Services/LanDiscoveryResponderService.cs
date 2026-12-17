using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using VT3CyberZone.Shared.Lan;

namespace VT3CyberZone.Server.Services;

/// <summary>
/// Dịch vụ lắng nghe gói tin UDP Broadcast trong cùng Wi-Fi/LAN và tự động trả về địa chỉ HTTP của Server
/// để các máy khác mở ứng dụng là kết nối vào luôn không cần cấu hình IP thủ công.
/// </summary>
public sealed class LanDiscoveryResponderService(
    IServer server,
    ILogger<LanDiscoveryResponderService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        UdpClient? udpClient = null;
        try
        {
            udpClient = new UdpClient();
            udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, LanDiscoveryProtocol.DiscoveryUdpPort));
            udpClient.EnableBroadcast = true;

            logger.LogInformation(
                "LAN Discovery responder đang lắng nghe UDP port {UdpPort} cho máy chủ {LanUrl}",
                LanDiscoveryProtocol.DiscoveryUdpPort,
                LanNetworkHelper.GetPrimaryDisplayLanUrl(ResolveListeningPort()));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Không thể mở cổng UDP {UdpPort} cho LAN Auto-Discovery. Máy khác vẫn có thể kết nối trực tiếp bằng IP.",
                LanDiscoveryProtocol.DiscoveryUdpPort);
            udpClient?.Dispose();
            return;
        }

        using (udpClient)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var received = await udpClient.ReceiveAsync(stoppingToken);
                    var text = Encoding.UTF8.GetString(received.Buffer).Trim();
                    if (!IsDiscoverPacket(text))
                    {
                        continue;
                    }

                    int port = ResolveListeningPort();
                    var candidateUrls = LanNetworkHelper.GetOrderedServerUrls(port, received.RemoteEndPoint.Address);
                    var announcement = new LanServerAnnouncement(
                        Magic: LanDiscoveryProtocol.AnnounceMagic,
                        ServerUrl: candidateUrls[0],
                        Port: port,
                        HostName: Environment.MachineName,
                        CandidateUrls: candidateUrls);

                    var payload = Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(announcement, LanDiscoveryProtocol.JsonOptions));

                    await udpClient.SendAsync(payload, payload.Length, received.RemoteEndPoint);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex)
                {
                    logger.LogDebug(ex, "Lỗi socket tạm thời trên LAN Discovery responder.");
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Lỗi xử lý gói tin LAN Discovery.");
                }
            }
        }
    }

    private static bool IsDiscoverPacket(string text)
    {
        if (string.Equals(text, LanDiscoveryProtocol.DiscoverMagic, StringComparison.Ordinal))
        {
            return true;
        }

        if (!text.StartsWith('{'))
        {
            return false;
        }

        try
        {
            var req = JsonSerializer.Deserialize<LanDiscoverRequest>(text, LanDiscoveryProtocol.JsonOptions);
            return req is not null && string.Equals(req.Magic, LanDiscoveryProtocol.DiscoverMagic, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private int ResolveListeningPort()
    {
        try
        {
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses is not null)
            {
                foreach (var address in addresses)
                {
                    var normalized = address.Replace("://*:", "://127.0.0.1:").Replace("://+:", "://127.0.0.1:");
                    if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && uri.Port > 0)
                    {
                        return uri.Port;
                    }
                }
            }
        }
        catch
        {
            // Fallback port mặc định
        }

        return LanDiscoveryProtocol.DefaultServerPort;
    }
}
