using System.Text.Json;

namespace Capture.Output;

/// <summary>
/// Reads the fields of a viewer's request one way in every parser: a field that is missing, or
/// null, is not given (null); one that is given but of the wrong kind, or out of range, is refused
/// with <c>refusal</c> (<see cref="RefusedException"/>), which the viewer is shown as it is.
/// </summary>
internal static class JsonFields
{
    /// <summary>The value of the field <paramref name="name"/>; null when it is missing or null.</summary>
    public static JsonElement? Get(JsonElement message, string name) =>
        message.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null ? value : null;

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public static int? Int(JsonElement? value, string refusal, int min = int.MinValue, int max = int.MaxValue) =>
        Given(value) is not { } given ? null
            : given.ValueKind == JsonValueKind.Number && given.TryGetInt32(out int number) && number >= min && number <= max ? number
            : throw new RefusedException(refusal);

    /// <summary>A number, whole or not, from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public static double? Number(JsonElement? value, string refusal, double min, double max) =>
        Given(value) is not { } given ? null
            : given.ValueKind == JsonValueKind.Number && given.TryGetDouble(out double number) && number >= min && number <= max ? number
            : throw new RefusedException(refusal);

    /// <summary>true or false.</summary>
    public static bool? Bool(JsonElement? value, string refusal) =>
        Given(value) is not { } given ? null
            : given.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new RefusedException(refusal),
            };

    /// <summary>One of an enum's names, in any letter case (<see cref="EnumNames"/>).</summary>
    public static T? Name<T>(JsonElement? value, string refusal)
        where T : struct, Enum =>
        Given(value) is not { } given ? null
            : (given.ValueKind == JsonValueKind.String ? EnumNames.Parse<T>(given.GetString()) : null) ?? throw new RefusedException(refusal);

    /// <summary>A string that is not empty.</summary>
    public static string? Text(JsonElement? value, string refusal) =>
        Given(value) is not { } given ? null
            : given.ValueKind == JsonValueKind.String && given.GetString() is { Length: > 0 } text ? text
            : throw new RefusedException(refusal);

    /// <summary>A list of strings.</summary>
    public static string[]? Strings(JsonElement? value, string refusal) =>
        Given(value) is not { } given ? null
            : given.ValueKind == JsonValueKind.Array && given.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                ? [.. given.EnumerateArray().Select(item => item.GetString()!)]
                : throw new RefusedException(refusal);

    private static JsonElement? Given(JsonElement? value) => value is { ValueKind: not JsonValueKind.Null } given ? given : null;
}
