namespace Capture;

/// <summary>
/// Enum values as people and clients write them: by name, in any letter case ("desktop"), as the
/// command line, capture.json and the viewer protocol take them, and in lower case when they are
/// listed or sent back.
/// </summary>
internal static class EnumNames
{
    /// <summary>The value named <paramref name="text"/>; null if it names none, or is a number or a combination ("separate,desktop").</summary>
    public static T? Parse<T>(string? text)
        where T : struct, Enum =>
        text is not null && !text.Contains(',') && !int.TryParse(text, out _) && Enum.TryParse(text, ignoreCase: true, out T value) && Enum.IsDefined(value)
            ? value
            : null;

    /// <summary>The names for people, in lower case and in the enum's order: "pci, sensitive or display".</summary>
    public static string List<T>()
        where T : struct, Enum
    {
        string[] names = [.. Enum.GetNames<T>().Select(name => name.ToLowerInvariant())];
        return names.Length == 1 ? names[0] : $"{string.Join(", ", names[..^1])} or {names[^1]}";
    }
}
