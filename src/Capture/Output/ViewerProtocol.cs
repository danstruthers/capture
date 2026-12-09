using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Capture.Video;

namespace Capture.Output;

/// <summary>Whether viewers are being sent media (<see cref="StreamServer.State"/>).</summary>
internal enum StreamingState
{
    /// <summary>Nothing is sent, and no WebRTC session is kept; viewers stay connected, and get the state.</summary>
    Stopped,

    /// <summary>Viewers are sent what they selected.</summary>
    Streaming,

    /// <summary>Nothing is sent for now, but the WebRTC sessions are kept, so that resuming is quick.</summary>
    Paused,
}

/// <summary>How a viewer gets its video and sound.</summary>
internal enum VideoMode
{
    /// <summary>H.264 video and Opus audio (G.711 for a browser that does not take Opus) over WebRTC.</summary>
    H264,

    /// <summary>
    /// VP8 video and Opus audio (G.711 for a browser that does not take Opus) over WebRTC, for a
    /// browser that cannot play H.264: from a VP8 encoder for viewers, while one watches. The
    /// recording is H.264 all the same.
    /// </summary>
    Vp8,

    /// <summary>JPEG pictures and raw PCM audio over the WebSocket itself.</summary>
    Jpeg,
}

/// <summary>
/// The messages between the capture client and its viewers: their JSON, the binary framing of
/// media on the WebSocket, and the checks on what viewers send. This file (the framing),
/// ViewerMessages.cs (what the capture client sends) and ViewerRequests.cs (what viewers send,
/// read by <see cref="ViewerRequest.Read"/>) are the one definition on this side; docs/protocol.md
/// describes it for people, and src/Capture/wwwroot/protocol.js is the other side: the messages
/// the page builds, and the values of the state it compares against (keep them in step with the
/// enums the state uses, here and beside the code they belong to: PauseReason, RedactionKind,
/// SourceKind and so on).
/// <para>
/// From the capture client: "state" (<see cref="StateMessage"/>, on connect, on every change and
/// once a second), "error" (<see cref="ErrorMessage"/>), "offer" (<see cref="OfferMessage"/>),
/// "close" (<see cref="CloseMessage"/>) and ICE candidates. From a viewer: "select"
/// (<see cref="SelectRequest"/>), "command" (<see cref="CommandRequest"/>), "configure"
/// (<see cref="ConfigureRequest"/>), "redact" (<see cref="RedactRequest"/>), "restart" (<see cref="RestartRequest"/>), and the WebRTC
/// answer and ICE candidates. JSON names are camelCase, and so are enum values ("h264").
/// </para>
/// <para>
/// A WebRTC session is numbered: its offer, its ICE candidates and its close carry the number as
/// "session", and so must the viewer's answer and candidates. Either side ignores signaling for a
/// session other than its current one, so that nothing meant for a session that has been replaced
/// reaches the new one. Only these messages end or start a session; the state does not.
/// </para>
/// <para>
/// Both sides ignore fields they do not know, except that a "configure" request refuses a setting
/// it does not know, so that a mistyped one changes nothing. A field that is null counts as not
/// given (<see cref="JsonFields"/>), except where null says something, and in a select's
/// "sources". A message the capture client does not understand gets an error with code "invalid".
/// </para>
/// </summary>
internal static class ViewerProtocol
{
    /// <summary>Binary message type: a JPEG picture of one stream.</summary>
    public const byte PictureMessage = 1;

    /// <summary>Binary message type: 20 ms of 16-bit little-endian PCM, 8 kHz mono.</summary>
    public const byte AudioMessage = 2;

    /// <summary>[type: 1 byte][stream number: 1 byte][timestamp: int64 little-endian, 100 ns units], then the payload.</summary>
    public const int MediaHeaderLength = 10;

    /// <summary>How every message is written and read: camelCase names, and enum values as camelCase strings.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>The message as JSON, written with <see cref="Json"/>.</summary>
    public static string Serialize<T>(T message) => JsonSerializer.Serialize(message, Json);

    /// <param name="request">The "id" of the request this refuses, when the viewer gave one.</param>
    /// <param name="code">For an error that answers no request: what it is about (<see cref="ErrorCodes"/>).</param>
    public static string Error(string message, JsonElement? request = null, string? code = null) => Serialize(new ErrorMessage(message, request, code));

    /// <summary>An ICE candidate of the WebRTC session with this number: the browser's candidate JSON, with "session" added.</summary>
    public static string Candidate(string candidateJson, int session)
    {
        JsonObject candidate = JsonNode.Parse(candidateJson)?.AsObject() ?? throw new ArgumentException("An ICE candidate has to be a JSON object.", nameof(candidateJson));
        candidate["session"] = session;
        return candidate.ToJsonString();
    }

    /// <summary>The "session" of a WebRTC answer or ICE candidate from a viewer; null if it has none.</summary>
    public static int? SessionOf(JsonElement message) =>
        message.TryGetProperty("session", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int session) ? session : null;

    /// <summary>A binary media message: the header, then <paramref name="payload"/>.</summary>
    /// <param name="number">The stream's <see cref="EncodedStream.Number"/> (0-255); 0 for audio.</param>
    public static byte[] MediaMessage(byte type, int number, long timestamp, ReadOnlySpan<byte> payload)
    {
        byte[] message = new byte[MediaHeaderLength + payload.Length];
        message[0] = type;
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)number, 255u, nameof(number));
        message[1] = (byte)number;
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(2), timestamp);
        payload.CopyTo(message.AsSpan(MediaHeaderLength));
        return message;
    }

    /// <summary>The message's "type", or null when it has none (WebRTC answers and ICE candidates are recognised by their fields).</summary>
    public static string? TypeOf(JsonElement message) =>
        message.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    /// <summary>The field's string; null if it is missing, null, or not a string.</summary>
    internal static string? GetString(JsonElement message, string name) =>
        message.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
