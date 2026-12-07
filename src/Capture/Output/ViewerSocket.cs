using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using AppLog = Capture.Log;

namespace Capture.Output;

/// <summary>
/// The WebSocket of one viewer, accepted by the server (<see cref="StreamServer"/>): it receives
/// the viewer's messages in a loop of its own (<see cref="RunAsync"/>) and hands them to its
/// <see cref="ViewerConnection"/>, whose sender thread sends through it.
/// </summary>
internal sealed class ViewerSocket : IViewerSocket
{
    /// <summary>The longest message a viewer may send; any request is far shorter. A longer one closes the connection.</summary>
    internal const int MaxMessageBytes = 1 << 20;

    /// <summary>
    /// How long closing waits for the close frame to go out, and then for the viewer to answer it,
    /// before the connection is simply dropped.
    /// </summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(2);

    private readonly WebSocket _socket;
    private readonly IQueryCollection _query;

    // Cancelled once the viewer has had its time to answer a close: the receive loop then gives up
    // on it, which aborts the socket.
    private readonly CancellationTokenSource _receiving = new();

    /// <param name="socket">The WebSocket, accepted.</param>
    /// <param name="query">The query string of the address the viewer connected to.</param>
    /// <param name="remoteEndPoint">The viewer's address and port, for the log.</param>
    /// <param name="fromThisPc">Whether the viewer is on this PC (<see cref="HttpRequests.FromThisPc"/>).</param>
    public ViewerSocket(WebSocket socket, IQueryCollection query, string remoteEndPoint, bool fromThisPc = false)
    {
        _socket = socket;
        _query = query;
        RemoteEndPoint = remoteEndPoint;
        FromThisPc = fromThisPc;
    }

    /// <inheritdoc/>
    public string RemoteEndPoint { get; }

    /// <inheritdoc/>
    public bool FromThisPc { get; }

    /// <inheritdoc/>
    public string? QueryValue(string name) => HttpRequests.Query(_query, name);

    /// <summary>Sends now, on the calling thread; only the connection's sender thread calls this (and the server, to refuse a client).</summary>
    public bool SendText(string text) => Send(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text);

    /// <summary>Sends now, on the calling thread; only the connection's sender thread calls this.</summary>
    public bool SendBytes(byte[] data) => Send(data, WebSocketMessageType.Binary);

    /// <inheritdoc/>
    public void Disconnect(bool withoutWaiting = false)
    {
        try
        {
            if (withoutWaiting)
            {
                // A close frame would wait behind a send that is stuck because the viewer stopped
                // reading (ViewerConnection.CloseIfStuck): drop the connection, which ends that send.
                _socket.Abort();
                return;
            }

            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                // Waits for a send in progress; if the time runs out, the socket is aborted.
                using var timeout = new CancellationTokenSource(CloseWait);
                _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Closing the connection to {RemoteEndPoint}: {ex.Message}");
        }
        finally
        {
            GiveUpAfter(CloseWait);
        }
    }

    /// <summary>
    /// Makes the viewer a client of <paramref name="server"/> (which may refuse it), then receives
    /// its messages until it closes the connection or the connection fails. Returns once it is over.
    /// </summary>
    public async Task RunAsync(StreamServer server)
    {
        ViewerConnection? connection = server.Open(this);
        var message = new ArrayBufferWriter<byte>();
        try
        {
            while (true)
            {
                Memory<byte> room = message.GetMemory(16 * 1024);
                ValueWebSocketReceiveResult received = await _socket.ReceiveAsync(room, _receiving.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                message.Advance(received.Count);
                if (message.WrittenCount > MaxMessageBytes)
                {
                    AppLog.Warn($"Client {RemoteEndPoint} sent a message of more than {MaxMessageBytes / 1024} KB.");
                    using var timeout = new CancellationTokenSource(CloseWait);
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, null, timeout.Token);
                    break;
                }

                if (received.EndOfMessage)
                {
                    // Binary messages mean nothing from a viewer.
                    if (received.MessageType == WebSocketMessageType.Text)
                    {
                        connection?.HandleMessage(Encoding.UTF8.GetString(message.WrittenSpan));
                    }

                    message.ResetWrittenCount();
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // It vanished, sent something that is not WebSocket, or did not answer a close in time.
            AppLog.Debug($"The connection to {RemoteEndPoint} ended: {ex.Message}");
        }
        finally
        {
            // Closes this side too if the viewer closed (or lost) the connection.
            connection?.Close("client disconnected");
            if (_socket.State != WebSocketState.Closed)
            {
                _socket.Abort();
            }

            _socket.Dispose();
            _receiving.Dispose();
        }
    }

    /// <summary>False if the send failed: the connection is closed, broken or aborted.</summary>
    private bool Send(byte[] data, WebSocketMessageType type)
    {
        if (_socket.State != WebSocketState.Open)
        {
            return false;
        }

        try
        {
            _socket.SendAsync(new ArraySegment<byte>(data), type, endOfMessage: true, CancellationToken.None).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug($"Send to {RemoteEndPoint} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>The receive loop stops waiting for the viewer after this long.</summary>
    private void GiveUpAfter(TimeSpan wait)
    {
        try
        {
            _receiving.CancelAfter(wait);
        }
        catch (ObjectDisposedException)
        {
            // The receive loop is over already.
        }
    }
}
