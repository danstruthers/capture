namespace Capture;

/// <summary>
/// Who asked for what is being done now, in this thread and what it awaits: a viewer, a program
/// over HTTP, this PC's command line, a key; and, when they gave their own token, the person in the
/// people file (--people). Set around carrying out a request; read where what it changes is written
/// down (the recordings' event logs, <see cref="Output.RecordingJournal"/>).
/// </summary>
internal static class RequestContext
{
    private static readonly AsyncLocal<string?> s_from = new();
    private static readonly AsyncLocal<string?> s_person = new();

    /// <summary>Who asked; null when nobody did (the capture client did it by itself).</summary>
    public static string? From => s_from.Value;

    /// <summary>The name of the person in the people file whose token the request came with; null when it came with none.</summary>
    public static string? Person => s_person.Value;

    /// <summary>Says who is asking until the result is disposed: <c>using (RequestContext.Asking("..."))</c>.</summary>
    /// <param name="from">Who is asking: "Alice Smith (a viewer at ...)", "the F9 key".</param>
    /// <param name="person">The name of the person in the people file whose token the request came with; null for none.</param>
    public static Scope Asking(string from, string? person = null)
    {
        var scope = new Scope(s_from.Value, s_person.Value);
        s_from.Value = from;
        s_person.Value = person;
        return scope;
    }

    /// <summary>Puts back who was asking before.</summary>
    public readonly struct Scope(string? previous, string? previousPerson) : IDisposable
    {
        /// <summary>Puts back who was asking before <see cref="Asking"/>, on this thread (and what it awaits).</summary>
        public void Dispose()
        {
            s_from.Value = previous;
            s_person.Value = previousPerson;
        }
    }
}
