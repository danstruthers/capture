using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Capture.Output;

/// <summary>What became of a control request that was not carried out: the error to answer with.</summary>
/// <param name="Code">"invalid" when the request could not be understood (<see cref="ErrorCodes"/>); null when it was, and was refused or failed.</param>
/// <param name="Failed">The capture client failed to do it, rather than refused.</param>
internal sealed record ControlError(string Message, string? Code, bool Failed = false);

/// <summary>
/// The requests that change the capture ("command", "configure" and "redact"), however they come:
/// from a viewer over the WebSocket, as an HTTP POST (<see cref="ControlEndpoint"/>), or from
/// <c>capture --pause</c> on this PC (<see cref="ControlPipe"/>). Each is read first, so that one
/// that cannot be understood ("invalid") is told apart from one that is understood and refused;
/// then it is carried out, and logged as coming from whoever sent it.
/// </summary>
internal static class ControlRequests
{
    private const int MaxLoggedRequestLength = 200;

    /// <summary>Whether a message of this type is a control request.</summary>
    public static bool IsControl([NotNullWhen(true)] string? type) => type is "command" or "configure" or "redact";

    /// <summary>
    /// Reads and carries out one control request (<paramref name="type"/> is one that
    /// <see cref="IsControl"/> takes). Returns null when it was done, or the error to answer with.
    /// Never throws.
    /// </summary>
    /// <param name="from">Who sent it, for the log: a viewer's name, "an HTTP client at ...", "this PC".</param>
    public static ControlError? Handle(string type, JsonElement request, IRemoteControl control, string from)
    {
        object parsed;
        try
        {
            parsed = type switch
            {
                "command" => CommandRequest.Parse(request),
                "redact" => RedactRequest.Parse(request),
                _ => ConfigureRequest.Parse(request),
            };
        }
        catch (Exception ex)
        {
            string message = ex is RefusedException ? ex.Message : $"The message could not be read: {ex.Message}";
            Log.Warn($"Ignored a message from {from}: {message}");
            return new ControlError(message, ErrorCodes.Invalid);
        }

        try
        {
            using RequestContext.Scope asking = RequestContext.Asking(from); // the recordings' event logs say who asked
            switch (parsed)
            {
                case CommandRequest command:
                    Log.Info($"Remote control from {from}: {command}");
                    control.Execute(command);
                    break;

                case RedactRequest redact:
                    Log.Info($"Remote control from {from}: {redact}");
                    control.Redact(redact);
                    break;

                default:
                    string text = request.GetRawText();
                    Log.Info($"Remote control from {from}: {(text.Length > MaxLoggedRequestLength ? $"{text[..MaxLoggedRequestLength]}..." : text)}");
                    control.Configure((ConfigureRequest)parsed);
                    break;
            }

            return null;
        }
        catch (RefusedException ex)
        {
            Log.Warn($"Remote control request refused: {ex.Message}");
            return new ControlError(ex.Message, null);
        }
        catch (Exception ex)
        {
            Log.Error($"Remote control request failed: {ex.Message}", ex);
            return new ControlError($"The capture client could not do that: {ex.Message}", null, Failed: true);
        }
    }
}
