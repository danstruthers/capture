using System.Text;

namespace Capture.Phone;

/// <summary>
/// What the phone dials: the digits, stars and hashes typed, which the SIP server makes sense of
/// (a phone number, a speed dial, 0 for the help line, *60, 911, *9 and a number to watch). The
/// spaces, dashes, dots and brackets people write numbers with are dropped; anything else (a
/// letter, a +, an address) is not a number.
/// </summary>
internal static class DialString
{
    /// <summary>The longest number dialed.</summary>
    public const int MaxLength = 32;

    /// <summary>The number in <paramref name="typed"/>, as it is dialed; null if it is not one.</summary>
    public static string? Clean(string? typed)
    {
        if (typed is null)
        {
            return null;
        }

        var dialed = new StringBuilder();
        foreach (char c in typed)
        {
            if (char.IsAsciiDigit(c) || c is '*' or '#')
            {
                dialed.Append(c);
            }
            else if (!(c is ' ' or '-' or '.' or '(' or ')' || char.IsWhiteSpace(c)))
            {
                return null;
            }
        }

        return dialed.Length is > 0 and <= MaxLength ? dialed.ToString() : null;
    }

    /// <summary>The number as the user part of a SIP address: a # is escaped (%23), as RFC 3261 has it; digits and * are not.</summary>
    public static string UserPart(string dialed) => dialed.Replace("#", "%23", StringComparison.Ordinal);

    /// <summary>A key of the dial pad as an RFC 4733 telephone event: 0-9, 10 for *, 11 for #; null for anything else.</summary>
    public static byte? EventOf(char key) => key switch
    {
        >= '0' and <= '9' => (byte)(key - '0'),
        '*' => 10,
        '#' => 11,
        _ => null,
    };
}
