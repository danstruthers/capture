using Capture.Output;

namespace Capture;

/// <summary>
/// capture --new-token: makes a token for a person in the people file (--people), as random as the
/// ones the capture client makes up for itself (<see cref="ViewerAccess.NewToken"/>), and prints it
/// with the line to add to the file, which holds only its SHA-256. The token is shown only this
/// once: it is kept nowhere. Needs nothing of the capture's machinery.
/// </summary>
internal static class NewTokenCommand
{
    /// <summary>Prints a new token and the people file's line for it; returns the exit code, 0.</summary>
    public static int Run(TextWriter output)
    {
        string token = ViewerAccess.NewToken();
        output.WriteLine("A new token. It is shown only this once: give it to the person it is for, who adds");
        output.WriteLine("?token=<it> to the capture client's address, and keep it nowhere else.");
        output.WriteLine();
        output.WriteLine($"  {token}");
        output.WriteLine();
        output.WriteLine("Add this to the \"people\" list of the people file (--people), with their name, and the role");
        output.WriteLine("\"view\" (watch only) or \"control\" (watch and control). It holds only the token's SHA-256:");
        output.WriteLine();
        output.WriteLine($"  {{ \"name\": \"<their name>\", \"role\": \"view\", \"tokenSha256\": \"{PeopleList.Sha256Of(token)}\" }}");
        return 0;
    }
}
