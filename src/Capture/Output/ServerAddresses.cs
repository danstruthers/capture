using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Capture.Output;

/// <summary>The addresses the server is reached at: those to show people, and the one WebRTC media is sent from.</summary>
internal static class ServerAddresses
{
    /// <summary>
    /// Where viewers can open the page of a server listening on <paramref name="listen"/> (its
    /// WebSocket is at the same address, ws:// in place of http:// and wss:// in place of
    /// https://): that address, or for every address (0.0.0.0) this PC's own first, then each IPv4
    /// address of each network adapter that is up, with the adapter's name.
    /// </summary>
    /// <param name="secure">Whether the server serves HTTPS (--cert): the addresses are https://.</param>
    public static IReadOnlyList<(string Url, string? Adapter)> ViewerAddresses(IPAddress listen, int port, bool secure = false)
    {
        if (!listen.Equals(IPAddress.Any))
        {
            return [(PageUrl(listen, port, secure), null)];
        }

        var found = new List<(string Url, string? Adapter)> { (PageUrl(IPAddress.Loopback, port, secure), "this PC") };
        try
        {
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation address in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address))
                    {
                        found.Add((PageUrl(address.Address, port, secure), adapter.Name));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // The adapters cannot be listed: this PC's own address is still right.
        }

        return found;
    }

    private static string PageUrl(IPAddress address, int port, bool secure) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"{Scheme(secure)}://[{address}]:{port}/" : $"{Scheme(secure)}://{address}:{port}/";

    private static string Scheme(bool secure) => secure ? "https" : "http";

    /// <summary>
    /// The address WebRTC media sockets are bound to for a listen address: that address when it
    /// names one adapter, otherwise none (all adapters). Loopback leaves them on all adapters as
    /// well: a browser on this PC may reach the media through any of its addresses.
    /// </summary>
    public static IPAddress? MediaBindAddress(IPAddress listen) =>
        IPAddress.IsLoopback(listen) || listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.IPv6Any) ? null : listen;
}
