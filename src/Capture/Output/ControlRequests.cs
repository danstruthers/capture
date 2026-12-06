using System.Text.Json;

namespace Capture.Output;

/// <summary>What became of a control request that was not carried out: the error to answer with.</summary>
/// <param name="Code">"invalid" when the request could not be understood (<see cref="ErrorCodes"/>); null when it was, and was refused or failed.</param>
/// <param name="Failed">The capture client failed to do it, rather than refused.</param>
internal sealed record ControlError(string Message, string? Code, bool Failed = false);

/// <summary>
/// The requests that change the capture (<see cref="ControlRequest"/>: "command", "configure" and
/// "redact"), however they come: from a viewer over the WebSocket, as an HTTP POST
/// (<see cref="ControlEndpoint"/>), or from <c>capture --pause</c> on this PC
/// (<see cref="ControlPipe"/>). Each is read first, so that one that cannot be understood
/// ("invalid") is told apart from one that is understood and refused; then it is carried out, and
/// logged as coming from whoever sent it.
/// </summary>
internal static class ControlRequests
{
    /// <summary>The refusal for a message that is not a control request.</summary>
    public const string NotControl = "That is not a command, configure or redact request.";

    private const int MaxLoggedRequestLength = 200;

    /// <summary>
    /// Reads a control request from its JSON text and carries it out. Returns null when it was
    /// done, or the error to answer with. Never throws.
    /// </summary>
    /// <param name="from">Who sent it, for the log and the event logs: "Alice Smith (an HTTP client at ...)", "this PC's command line".</param>
    /// <param name="person">The name of the person in the people file whose token it came with, for the event logs; null for none.</param>
    /// <param name="id">The request's "id", if it could be read, for the answer.</param>
    public static ControlError? Handle(string json, IRemoteControl control, string from, out JsonElement? id, string? person = null)
    {
        id = null;
        ControlRequest request;
        try
        {
            request = ViewerRequest.Read(json, out id) as ControlRequest ?? throw new RefusedException(NotControl);
        }
        catch (Exception ex)
        {
            return Unreadable(ex, from);
        }

        return Handle(request, control, from, person);
    }

    /// <summary>Carries out a control request that has been read. Returns null when it was done, or the error to answer with. Never throws.</summary>
    /// <param name="from">Who sent it, for the log and the event logs: "a viewer at ...", "Alice Smith (an HTTP client at ...)", "this PC's command line".</param>
    /// <param name="person">The name of the person in the people file whose token it came with, for the event logs; null for none.</param>
    public static ControlError? Handle(ControlRequest request, IRemoteControl control, string from, string? person = null)
    {
        try
        {
            using RequestContext.Scope asking = RequestContext.Asking(from, person); // the recordings' event logs say who asked
            string text = request.ToString();
            Log.Info($"Remote control from {from}: {(text.Length > MaxLoggedRequestLength ? $"{text[..MaxLoggedRequestLength]}..." : text)}");
            switch (request)
            {
                case CommandRequest command:
                    control.Execute(command);
                    break;

                case RedactRequest redact:
                    control.Redact(redact);
                    break;

                case ConfigureRequest configure:
                    control.Configure(configure);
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

    /// <summary>The "invalid" error for a message that could not be read (<see cref="ViewerRequest.Read"/> threw <paramref name="exception"/>), logged.</summary>
    public static ControlError Unreadable(Exception exception, string from)
    {
        string message = exception is RefusedException ? exception.Message : $"The message could not be read: {exception.Message}";
        Log.Warn($"Ignored a message from {from}: {message}");
        return new ControlError(message, ErrorCodes.Invalid);
    }
}
