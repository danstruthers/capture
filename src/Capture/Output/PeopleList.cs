using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Capture.Output;

/// <summary>What a person in the people file (--people) may do with their token.</summary>
internal enum PersonRole
{
    /// <summary>Watch only, as with the view-only token (<see cref="ViewerRights.Watch"/>).</summary>
    View,

    /// <summary>Watch and control, as with the shared token (<see cref="ViewerRights.Control"/>), so far as --no-remote-control allows.</summary>
    Control,
}

/// <summary>One person in the people file: a name, a role, and the SHA-256 of the person's own token.</summary>
/// <param name="Name">How the log, the event logs and the viewer page name them: "Alice Smith", "Training room".</param>
/// <param name="TokenSha256">The SHA-256 of the token's UTF-8 bytes, as 64 lower-case hex digits. The token itself is kept nowhere.</param>
internal sealed record Person(string Name, PersonRole Role, string TokenSha256);

/// <summary>
/// The people who may watch or control this capture client, each with a token of their own
/// (--people): read from a JSON file that holds only each token's SHA-256, so that a copy of the
/// file gives nobody a token.
/// <code>
/// { "people": [ { "name": "Alice Smith", "role": "control", "tokenSha256": "&lt;64 hex digits&gt;" } ] }
/// </code>
/// A token is checked by hashing it and comparing the hash with every person's, in constant time,
/// whichever matches (<see cref="Find"/>). The list never changes; <see cref="PeopleFile"/> puts a
/// new one in its place when the file changes.
/// </summary>
internal sealed class PeopleList
{
    /// <summary>The longest name: names are shown in the log, the event logs and the pages.</summary>
    public const int MaxNameLength = 100;

    private static readonly JsonDocumentOptions Format = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private PeopleList(IReadOnlyList<Person> people) => People = people;

    /// <summary>Everyone in the file, in its order.</summary>
    public IReadOnlyList<Person> People { get; }

    /// <summary>Whether anyone in the list may control the capture.</summary>
    public bool AnyoneControls => People.Any(person => person.Role == PersonRole.Control);

    /// <summary>A token's SHA-256, as the people file holds it: 64 lower-case hex digits.</summary>
    public static string Sha256Of(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The person whose token this is, or null. Every person's hash is compared, in constant time,
    /// whichever matches, so that the time taken says nothing about who it was or how near a guess came.
    /// </summary>
    public Person? Find(string? token)
    {
        if (token is null)
        {
            return null;
        }

        byte[] given = Encoding.ASCII.GetBytes(Sha256Of(token));
        Person? found = null;
        foreach (Person person in People)
        {
            if (CryptographicOperations.FixedTimeEquals(given, Encoding.ASCII.GetBytes(person.TokenSha256)))
            {
                found = person;
            }
        }

        return found;
    }

    /// <summary>The person with this token's SHA-256 (as <see cref="Person.TokenSha256"/>), or null: who a connected client is in a new list.</summary>
    public Person? FindByHash(string tokenSha256) => People.FirstOrDefault(person => person.TokenSha256 == tokenSha256);

    /// <summary>Whether the two lists have the same people, with the same roles and tokens, in the same order.</summary>
    public bool SameAs(PeopleList other) => People.SequenceEqual(other.People);

    /// <summary>Reads the people file. Throws <see cref="ArgumentException"/>, saying what is wrong and with which person, if it cannot be read or used.</summary>
    public static PeopleList Read(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ArgumentException($"The people file {path} does not exist.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"The people file {path} cannot be read: {ex.Message}");
        }

        try
        {
            return Parse(json);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"In the people file {path}: {ex.Message}");
        }
    }

    /// <summary>Reads the people file's JSON. Throws <see cref="ArgumentException"/>, saying what is wrong and with which person.</summary>
    public static PeopleList Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, Format);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"it is not valid JSON ({ex.Message})");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("people", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("it has to hold an object with a list of people: { \"people\": [ { \"name\": ..., \"role\": ..., \"tokenSha256\": ... } ] }");
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name != "people")
                {
                    throw new ArgumentException($"\"{property.Name}\" is not something the people file holds; it holds only \"people\".");
                }
            }

            var people = new List<Person>();
            int number = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                number++;
                Person person = ReadPerson(entry, number);
                string which = $"person {number} (\"{person.Name}\")";
                if (people.FirstOrDefault(other => other.Name.Equals(person.Name, StringComparison.OrdinalIgnoreCase)) is { } sameName)
                {
                    throw new ArgumentException($"{which} has the name of person {people.IndexOf(sameName) + 1}; each name has to be different (case does not count).");
                }

                if (people.FirstOrDefault(other => other.TokenSha256 == person.TokenSha256) is { } sameToken)
                {
                    throw new ArgumentException($"{which} has the same token as person {people.IndexOf(sameToken) + 1} (\"{sameToken.Name}\"); each person needs a token of their own (capture --new-token).");
                }

                people.Add(person);
            }

            return new PeopleList(people);
        }
    }

    private static Person ReadPerson(JsonElement entry, int number)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"person {number} has to be an object: {{ \"name\": ..., \"role\": ..., \"tokenSha256\": ... }}");
        }

        string? name = Text(entry, "name", number);
        string which = name is null ? $"person {number}" : $"person {number} (\"{Shortened(name)}\")";
        foreach (JsonProperty property in entry.EnumerateObject())
        {
            if (property.Name == "token")
            {
                throw new ArgumentException($"{which} has a \"token\": the people file holds only the SHA-256 of each token (\"tokenSha256\"), never the token itself. capture --new-token prints both.");
            }

            if (property.Name is not ("name" or "role" or "tokenSha256"))
            {
                throw new ArgumentException($"{which} has \"{property.Name}\", which a person does not have; a person has \"name\", \"role\" and \"tokenSha256\".");
            }
        }

        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException($"{which} has no name; give each person a \"name\" (shown in the log and the pages).");
        }

        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"{which} has a name of {name.Length} characters; it can have at most {MaxNameLength}.");
        }

        if (name.Any(char.IsControl))
        {
            throw new ArgumentException($"{which} has a control character (a line break, a tab, ...) in its name.");
        }

        PersonRole role = Text(entry, "role", number)?.Trim().ToLowerInvariant() switch
        {
            "view" => PersonRole.View,
            "control" => PersonRole.Control,
            null => throw new ArgumentException($"{which} has no role; give it \"role\": \"view\" (watch only) or \"control\" (watch and control)."),
            var other => throw new ArgumentException($"{which} has the role \"{Shortened(other)}\"; a role is \"view\" (watch only) or \"control\" (watch and control)."),
        };

        string hash = Text(entry, "tokenSha256", number)?.Trim() ?? string.Empty;
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException($"{which} has no \"tokenSha256\" of 64 hex digits, the SHA-256 of their token. capture --new-token makes a token and prints its SHA-256.");
        }

        return new Person(name, role, hash.ToLowerInvariant());
    }

    /// <summary>A text field; null when it is missing or null. Throws if it is something other than text.</summary>
    private static string? Text(JsonElement entry, string field, int number) =>
        !entry.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString()
        : throw new ArgumentException($"the \"{field}\" of person {number} has to be text, in quotes.");

    /// <summary>Text from the file as an error message quotes it: at most 40 characters, with no control characters.</summary>
    private static string Shortened(string text)
    {
        string clean = new([.. text.Select(c => char.IsControl(c) ? ' ' : c)]);
        return clean.Length <= 40 ? clean : $"{clean[..40]}...";
    }
}
