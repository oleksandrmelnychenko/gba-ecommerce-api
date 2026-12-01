using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace GBA.Common.Middleware;

public static class RequestClientAddress {
    private const string _forwardedForHeader = "X-Forwarded-For";

    public static string Resolve(HttpContext context) {
        IPAddress remoteIp = context.Connection.RemoteIpAddress;
        string forwarded = IsPrivateOrLoopback(remoteIp) ? GetForwardedFor(context) : null;

        return forwarded ?? remoteIp?.ToString() ?? "unknown";
    }

    public static string GetForwardedFor(HttpContext context) {
        string value = context.Request.Headers[_forwardedForHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value)) return null;

        string first = value.Split(',')[0].Trim();
        return IPAddress.TryParse(first, out IPAddress ipAddress) ? ipAddress.ToString() : null;
    }

    public static bool IsPrivateOrLoopback(IPAddress address) {
        if (address is null) return false;
        if (IPAddress.IsLoopback(address)) return true;

        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }

        byte[] bytes = address.GetAddressBytes();
        return address.AddressFamily switch {
            AddressFamily.InterNetwork =>
                bytes[0] == 10 ||
                bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31 ||
                bytes[0] == 192 && bytes[1] == 168,
            AddressFamily.InterNetworkV6 =>
                bytes[0] == 0xfd || bytes[0] == 0xfc,
            _ => false
        };
    }
}
