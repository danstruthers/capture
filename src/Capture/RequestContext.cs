namespace Capture;

/// <summary>
/// Who asked for what is being done now, in this thread and what it awaits: a viewer, a program
/// over HTTP, this PC's command line, a key. Set around carrying out a request; read where what it
/// changes is written down (the recordings' event logs, <see cref="Output.RecordingJournal"/>).
/// </summary>
internal static class RequestContext
{
    private static readonly AsyncLocal<string?> s_from = new();

    /// <summary>Who asked; null when nobody did (the capture client did it by itself).</summary>
    public static string? From => s_from.Value;

    /// <summary>Says who is asking until the result is disposed: <c>using (RequestContext.Asking("..."))</c>.</summary>
    public static Scope Asking(string from)
    {
        var scope = new Scope(s_from.Value);
        s_from.Value = from;
        return scope;
    }

    /// <summary>Puts back who was asking before.</summary>
    public readonly struct Scope(string? previous) : IDisposable
    {
        /// <summary>Puts back who was asking before <see cref="Asking"/>, on this thread (and what it awaits).</summary>
        public void Dispose() => s_from.Value = previous;
    }
}
