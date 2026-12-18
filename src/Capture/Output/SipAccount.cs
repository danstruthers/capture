using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Capture.Output;

/// <summary>How the capture client reaches its SIP server.</summary>
internal enum SipTransportKind
{
    /// <summary>One TCP connection, kept open: the server sends calls back on it, whatever lies between (NAT, Docker).</summary>
    Tcp,

    /// <summary>UDP datagrams: the server has to be able to reach this PC's address for calls.</summary>
    Udp,

    /// <summary>As <see cref="Tcp"/>, inside TLS, with the server's certificate checked: for a server on the internet. The calls' media are SRTP then.</summary>
    Tls,
}

/// <summary>
/// Who the capture client registers as with a SIP server (--sip), and where that server is:
/// sip:user@host:port, over TCP unless ;transport=udp or ;transport=tls.
/// </summary>
/// <param name="User">The user part of its address: what callers dial ("capture", or a number).</param>
/// <param name="Host">The SIP server: a name, an IPv4 address, or an IPv6 address (without brackets).</param>
/// <param name="Port">The SIP server's port.</param>
/// <param name="Transport">How it is reached.</param>
/// <param name="Password">The password the server may ask for (digest authentication); null for none.</param>
/// <param name="TrustsServer">Whether calls the server passes on need no token (--sip-trust): the server decides who may call, a caller without a token may only watch, and SIP from anywhere else is refused.</param>
/// <param name="AuthorityFile">A file with the certificates of the authorities to believe about the server's, over TLS (--sip-ca); null for those Windows trusts (<see cref="SipServerTrust"/>).</param>
internal sealed record SipAccount(string User, string Host, int Port, SipTransportKind Transport, string? Password = null, bool TrustsServer = false, string? AuthorityFile = null)
{
    /// <summary>The usual SIP port, when the address names none.</summary>
    public const int DefaultPort = 5060;

    /// <summary>The usual port of SIP over TLS, when the address names none.</summary>
    public const int DefaultTlsPort = 5061;

    /// <summary>Whether it is encrypted: SIP over TLS, and so the calls' sound and video as SRTP (<see cref="SipMedia"/>).</summary>
    public bool Encrypted => Transport == SipTransportKind.Tls;

    /// <summary>The address it registers, as callers know it: sip:capture@10.1.10.39:5060.</summary>
    public string AddressOfRecord => $"sip:{User}@{HostAndPort}";

    /// <summary>The server, as SIPSorcery's registration takes it: 10.1.10.39:5060;transport=tcp.</summary>
    public string Server => $"{HostAndPort};transport={Transport.ToString().ToLowerInvariant()}";

    /// <summary>Whether the server is named by an IPv6 address, so that the capture client's end of the connection has to be IPv6 too.</summary>
    public bool IsIPv6 => IPAddress.TryParse(Host, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    private string HostAndPort => IsIPv6 ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    /// <summary>
    /// Reads "[sip:]user@host[:port][;transport=tcp|udp|tls]"; the host may be an IPv6 address in
    /// brackets. Throws <see cref="FormatException"/>, saying what is wrong, for anything else.
    /// </summary>
    public static SipAccount Parse(string text)
    {
        string rest = text.Trim();
        if (rest.StartsWith("sip:", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[4..];
        }

        var transport = SipTransportKind.Tcp;
        int semicolon = rest.IndexOf(';');
        if (semicolon >= 0)
        {
            string parameter = rest[(semicolon + 1)..].Trim();
            rest = rest[..semicolon];
            transport = parameter.ToLowerInvariant() switch
            {
                "transport=tcp" => SipTransportKind.Tcp,
                "transport=udp" => SipTransportKind.Udp,
                "transport=tls" => SipTransportKind.Tls,
                _ => throw new FormatException($"the only parameter it takes is ;transport=tcp, ;transport=udp or ;transport=tls, not ;{parameter}"),
            };
        }

        int at = rest.LastIndexOf('@');
        if (at <= 0)
        {
            throw new FormatException("it needs a user and the SIP server, as in capture@10.1.10.39");
        }

        string user = rest[..at];
        if (!user.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')' or '+'))
        {
            throw new FormatException($"the user '{user}' may have only letters, digits and - _ . ! ~ * ' ( ) +");
        }

        string server = rest[(at + 1)..];
        string host;
        string? port = null;
        if (server.StartsWith('['))
        {
            int close = server.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(server[1..close], out IPAddress? v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new FormatException($"'{server}' is not an IPv6 address in brackets");
            }

            host = server[1..close];
            string after = server[(close + 1)..];
            if (after.Length > 0)
            {
                port = after.StartsWith(':') ? after[1..] : throw new FormatException($"'{after}' after the address should be :port");
            }
        }
        else
        {
            int colon = server.LastIndexOf(':');
            host = colon >= 0 ? server[..colon] : server;
            port = colon >= 0 ? server[(colon + 1)..] : null;
            if (host.Length == 0 || host.Contains(':') || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
            {
                throw new FormatException($"'{host}' is not a host name or an IPv4 address");
            }
        }

        int portNumber = transport == SipTransportKind.Tls ? DefaultTlsPort : DefaultPort;
        if (port is not null && (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out portNumber) || portNumber is < 1 or > 65535))
        {
            throw new FormatException($"the port '{port}' should be a number from 1 to 65535");
        }

        return new SipAccount(user, host, portNumber, transport);
    }
}
