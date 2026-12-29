using System.Net;
using System.Net.Sockets;
using SIPSorcery.Net;

namespace Capture.Tests;

/// <summary>
/// A STUN server on 127.0.0.1 that tells whoever asks that they are at <see cref="Mapped"/>, as one
/// on the internet tells a PC behind a router the router's address; it can take its time, or never
/// answer.
/// </summary>
internal sealed class StandInStunServer : IDisposable
{
    /// <summary>The address it says everyone has: one for examples (RFC 5737), no one's.</summary>
    public static readonly IPEndPoint Mapped = new(IPAddress.Parse("203.0.113.7"), 40007);

    private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private int _requests;

    private readonly bool _refuses;

    /// <param name="answersAfter">How long each answer takes; null to never answer.</param>
    /// <param name="refuses">Whether its answers are errors, without an address.</param>
    public StandInStunServer(TimeSpan? answersAfter, bool refuses = false)
    {
        _refuses = refuses;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    UdpReceiveResult request = await _socket.ReceiveAsync();
                    Interlocked.Increment(ref _requests);
                    if (answersAfter is { } wait)
                    {
                        _ = AnswerAsync(request, wait);
                    }
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // The test is over.
            }
        });
    }

    /// <summary>As --stun takes it.</summary>
    public string Url => $"stun:127.0.0.1:{((IPEndPoint)_socket.Client.LocalEndPoint!).Port}";

    /// <summary>How many requests have come.</summary>
    public int Requests => _requests;

    public void Dispose() => _socket.Dispose();

    private async Task AnswerAsync(UdpReceiveResult request, TimeSpan wait)
    {
        await Task.Delay(wait);
        var answer = new STUNMessage(_refuses ? STUNMessageTypesEnum.BindingErrorResponse : STUNMessageTypesEnum.BindingSuccessResponse);
        answer.Header.TransactionId = STUNMessage.ParseSTUNMessage(request.Buffer, request.Buffer.Length).Header.TransactionId;
        answer.Attributes.Add(_refuses
            ? new STUNErrorCodeAttribute(500, "Server Error")
            : new STUNXORAddressAttribute(STUNAttributeTypesEnum.XORMappedAddress, Mapped.Port, Mapped.Address, answer.Header.TransactionId));
        try
        {
            await _socket.SendAsync(answer.ToByteBuffer(null, false), request.RemoteEndPoint);
        }
        catch (ObjectDisposedException)
        {
            // The test is over.
        }
    }
}
