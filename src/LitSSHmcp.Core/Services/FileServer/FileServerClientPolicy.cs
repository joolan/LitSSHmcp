using System.Net;
using System.Net.Sockets;
using LitSSHmcp.Core.Services.Proxy;

namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>文件服务器客户端范围：默认仅回环与私有网段；可加 CIDR 或显式允许公网。</summary>
public static class FileServerClientPolicy
{
    public static bool IsAllowed(IPAddress? client, FileServerOptions options)
    {
        if (client is null)
            return false;

        client = ProxyPolicy.NormalizeAddress(client);
        if (options.AllowedClientCidrs is { Count: > 0 })
            return ProxyPolicy.IsClientAllowed(client, options.AllowedClientCidrs);
        if (options.AllowPublicClients)
            return true;
        return IsLocalNetwork(client);
    }

    public static bool IsLoopback(IPAddress? address)
    {
        if (address is null)
            return false;
        address = ProxyPolicy.NormalizeAddress(address);
        return IPAddress.IsLoopback(address);
    }

    /// <summary>回环、RFC1918 私有、链路本地、CGNAT 与 IPv6 ULA/链路本地。</summary>
    public static bool IsLocalNetwork(IPAddress address)
    {
        address = ProxyPolicy.NormalizeAddress(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address))
                return true;
            if (address.IsIPv6Multicast)
                return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
                return true;

            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC;      // fc00::/7
        }

        var v4 = address.GetAddressBytes();
        if (v4.Length != 4)
            return false;

        return v4[0] switch
        {
            10 => true,
            127 => true,
            100 when v4[1] is >= 64 and <= 127 => true,   // 100.64.0.0/10 CGNAT / Tailscale
            169 when v4[1] == 254 => true,                // 169.254.0.0/16
            172 when v4[1] is >= 16 and <= 31 => true,    // 172.16.0.0/12
            192 when v4[1] == 168 => true,                // 192.168.0.0/16
            _ => false
        };
    }
}
