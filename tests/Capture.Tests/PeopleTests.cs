using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capture.Output;
using Capture.Video;

namespace Capture.Tests;

/// <summary>
/// People with tokens of their own (--people, <see cref="PeopleList"/>, <see cref="PeopleFile"/>):
/// what the file holds and what it refuses, who a token is, the file read again as it changes,
/// and what a person's viewer is told and their requests are noted as.
/// </summary>
public sealed partial class PeopleTests : IDisposable
{
    private const string AliceToken = "alice-token-0123456789";
    private const string RoomToken = "training-room-token-42";
    private const string BobToken = "bob-token-9876543210";
    private const string PauseForPci = """{"type":"command","target":"recording","action":"pause","reason":"pci"}""";
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly IReadOnlySet<string> ThisPc = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CAPTURE-PC" };

    private readonly string _folder = Directory.CreateTempSubdirectory("capture-people-").FullName;
    private readonly TestStreamServers _servers = new();
    private readonly List<PeopleFile> _files = [];
    private DateTime _written = DateTime.UtcNow.AddMinutes(-10);

    public void Dispose()
    {
        _servers.Dispose();
        foreach (PeopleFile file in _files)
        {
            file.Dispose();
        }

        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void A_people_file_lists_each_person_with_their_role_and_only_the_hash_of_their_token()
    {
        PeopleList people = PeopleList.Parse("""
            // Comments are allowed, as in capture.json.
            { "people": [
                { "name": "  Alice Smith ", "role": "control", "tokenSha256": "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef" },
                { "name": "Training room", "role": "view", "tokenSha256": "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210" },
            ] }
            """);

        Assert.Equal(
            [new Person("Alice Smith", PersonRole.Control, Hash), new Person("Training room", PersonRole.View, "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210")],
            people.People);
        Assert.True(people.AnyoneControls);
        Assert.False(PeopleList.Parse("""{ "people": [] }""").AnyoneControls);
    }

    [Fact]
    public void A_token_is_known_as_its_person_and_any_other_as_nobody()
    {
        PeopleList people = PeopleList.Parse(AliceAndRoom());

        Assert.Equal("Alice Smith", people.Find(AliceToken)?.Name);
        Assert.Equal(PersonRole.View, people.Find(RoomToken)?.Role);
        Assert.Null(people.Find(null));
        Assert.Null(people.Find(string.Empty));
        Assert.Null(people.Find(AliceToken + "x"));
        Assert.Null(people.Find(PeopleList.Sha256Of(AliceToken))); // the hash is not the token
        Assert.Equal(64, PeopleList.Sha256Of(AliceToken).Length);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""[]""", "list of people")]
    [InlineData("""{ "persons": [] }""", "list of people")]
    [InlineData("""{ "people": [], "admins": [] }""", "\"admins\" is not something the people file holds")]
    [InlineData("""{ "people": [ "Alice" ] }""", "person 1 has to be an object")]
    [InlineData("""{ "people": [ { "role": "view", "tokenSha256": "HASH" } ] }""", "person 1 has no name")]
    [InlineData("""{ "people": [ { "name": "   ", "role": "view", "tokenSha256": "HASH" } ] }""", "has no name")]
    [InlineData("""{ "people": [ { "name": 42, "role": "view", "tokenSha256": "HASH" } ] }""", "\"name\" of person 1 has to be text")]
    [InlineData("""{ "people": [ { "name": "LONG", "role": "view", "tokenSha256": "HASH" } ] }""", "at most 100")]
    [InlineData("""{ "people": [ { "name": "Alice\tSmith", "role": "view", "tokenSha256": "HASH" } ] }""", "control character")]
    [InlineData("""{ "people": [ { "name": "Alice", "tokenSha256": "HASH" } ] }""", "person 1 (\"Alice\") has no role")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "admin", "tokenSha256": "HASH" } ] }""", "the role \"admin\"")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "view" } ] }""", "64 hex digits")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "view", "tokenSha256": "0123456789abcdef" } ] }""", "64 hex digits")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "view", "tokenSha256": "zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" } ] }""", "64 hex digits")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "view", "token": "alice-token-0123456789" } ] }""", "never the token itself")]
    [InlineData("""{ "people": [ { "name": "Alice", "role": "view", "tokenSha256": "HASH", "email": "a@example.com" } ] }""", "has \"email\"")]
    [InlineData("""{ "people": [ { "name": "Bob", "role": "view", "tokenSha256": "HASH" }, { "name": "Alice", "role": "control", "tokenSha256": "HASH" } ] }""", "person 2 (\"Alice\") has the same token as person 1 (\"Bob\")")]
    [InlineData("""{ "people": [ { "name": "Alice Smith", "role": "view", "tokenSha256": "HASH" }, { "name": "alice smith", "role": "view", "tokenSha256": "OTHER" } ] }""", "person 2 (\"alice smith\") has the name of person 1")]
    public void Each_mistake_in_the_people_file_is_refused_saying_which_person(string json, string expected)
    {
        json = json.Replace("HASH", Hash).Replace("OTHER", PeopleList.Sha256Of(BobToken)).Replace("LONG", new string('x', PeopleList.MaxNameLength + 1));

        ArgumentException refused = Assert.Throws<ArgumentException>(() => PeopleList.Parse(json));

        Assert.Contains(expected, refused.Message);
        Assert.DoesNotContain("alice-token", refused.Message); // a token pasted by mistake is not repeated
    }

    [Fact]
    public void A_people_file_that_is_missing_or_wrong_is_refused_naming_the_file()
    {
        string missing = Path.Combine(_folder, "missing.json");
        Assert.Contains($"{missing} does not exist", Assert.Throws<ArgumentException>(() => PeopleFile.Load(missing)).Message);

        string wrong = Write("""{ "people": [ { "name": "Alice", "role": "boss", "tokenSha256": "x" } ] }""");
        ArgumentException refused = Assert.Throws<ArgumentException>(() => PeopleFile.Load(wrong));
        Assert.Contains($"In the people file {wrong}: person 1 (\"Alice\")", refused.Message);
    }

    [Fact]
    public void Each_person_gets_the_rights_of_their_role_and_the_shared_tokens_still_work_beside_them()
    {
        PeopleFile people = Load(AliceAndRoom());
        StreamSettings both = Settings(people, token: "full-token-0123", viewToken: "view-token-4567");

        ClientIdentity alice = ViewerAccess.IdentityOf(AliceToken, both);
        Assert.Equal(("Alice Smith", ViewerRights.Control, PersonRole.Control), (alice.Name, alice.Rights, alice.Role));
        Assert.Equal("Alice Smith (a viewer at 10.0.0.5:50123)", alice.Describe("a viewer at 10.0.0.5:50123"));
        ClientIdentity room = ViewerAccess.IdentityOf(RoomToken, both);
        Assert.Equal(("Training room", ViewerRights.Watch, PersonRole.View), (room.Name, room.Rights, room.Role));
        Assert.Equal(ClientIdentity.SharedToken, ViewerAccess.IdentityOf("full-token-0123", both));
        Assert.Equal(ClientIdentity.ViewOnlyToken, ViewerAccess.IdentityOf("view-token-4567", both));
        Assert.Equal("a viewer at 10.0.0.5:50123", ClientIdentity.SharedToken.Describe("a viewer at 10.0.0.5:50123"));
        Assert.Equal(ClientIdentity.Nobody, ViewerAccess.IdentityOf("someone-else-0123", both));

        // With a people file and no shared token, a token is needed all the same.
        StreamSettings peopleOnly = Settings(people);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf(null, peopleOnly).Rights);
        Assert.Equal(ViewerRights.None, ViewerAccess.IdentityOf("anything", peopleOnly).Rights);
        Assert.Equal(ViewerRights.Control, ViewerAccess.IdentityOf(AliceToken, peopleOnly).Rights);
        Assert.Contains("needs a token", _servers.Create(people: people).Admit(null));
    }

    [Fact]
    public void With_a_people_file_and_no_token_no_shared_token_is_made_up()
    {
        string path = Write(AliceAndRoom());
        string config = Path.Combine(_folder, "capture.json");
        File.WriteAllText(config, "{}");
        Options Parsed(params string[] args) => Options.Load(["--config", config, .. args]);

        Assert.Equal(path, Parsed("--people", path).People);
        Assert.Null(Parsed("--people", path, "--people", "none").People);
        Assert.Null(CaptureSession.FullToken(Parsed("--people", path, "--bind", "0.0.0.0")));
        Assert.Null(CaptureSession.FullToken(Parsed("--people", path, "--view-token", "view-only-secret")));
        Assert.Equal("given-secret", CaptureSession.FullToken(Parsed("--people", path, "--token", "given-secret")));
        Assert.NotNull(CaptureSession.FullToken(Parsed("--bind", "0.0.0.0"))); // as before, without one
        string warning = Assert.Single(StartupNotices.ExposureWarnings(Parsed("--people", path, "--bind", "0.0.0.0", "--cert-thumbprint", new string('A', 40)), token: null));
        Assert.Contains("anyone on the network who has one of its tokens can watch the capture, and control it if that token may", warning);

        File.WriteAllText(config, $$"""{ "people": {{JsonSerializer.Serialize(path)}} }""");
        Assert.Equal(path, Parsed().People);
    }

    [Fact]
    public void A_changed_people_file_takes_effect_and_an_invalid_change_keeps_the_list_in_force()
    {
        PeopleFile people = Load(AliceAndRoom());
        var changes = new List<(PeopleList Before, PeopleList After)>();
        people.Changed += (before, after) => changes.Add((before, after));
        Assert.False(people.Check()); // nothing changed

        Rewrite(People(Entry("Training room", "control", RoomToken), Entry("Bob", "view", BobToken)));
        Assert.True(people.Check());
        Assert.Equal(["Training room", "Bob"], people.Current.People.Select(person => person.Name));
        Assert.Equal(["Alice Smith", "Training room"], Assert.Single(changes).Before.People.Select(person => person.Name));
        Assert.Null(people.Current.Find(AliceToken));

        // A mistake leaves the list as it was, and is not read again until the file changes again.
        Rewrite("""{ "people": [ { "name": "Bob", "role": "superuser", "tokenSha256": "x" } ] }""");
        Assert.False(people.Check());
        Assert.False(people.Check());
        Assert.Equal(["Training room", "Bob"], people.Current.People.Select(person => person.Name));

        File.Delete(people.Path);
        Assert.False(people.Check());
        Assert.Equal(2, people.Current.People.Count);

        Rewrite(AliceAndRoom());
        Assert.True(people.Check());
        Assert.Equal(["Alice Smith", "Training room"], people.Current.People.Select(person => person.Name));
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public void A_change_to_the_people_file_is_noticed_by_itself()
    {
        PeopleFile people = Load(AliceAndRoom());
        using var changed = new ManualResetEventSlim(false);
        people.Changed += (_, _) => changed.Set();
        people.Watch(checkInterval: TimeSpan.FromMilliseconds(200), settleTime: TimeSpan.FromMilliseconds(50));

        Rewrite(People(Entry("Bob", "control", BobToken)));

        Assert.True(changed.Wait(TestTimeouts.Slow), "the change was not noticed");
        Assert.Equal("Bob", Assert.Single(people.Current.People).Name);
    }

    [Fact]
    public void Someone_removed_from_the_people_file_is_disconnected_and_someone_whose_role_went_down_too()
    {
        PeopleFile people = Load(AliceAndRoom());
        StreamServer server = _servers.Create(token: "full-token-0123", people: people);
        var aliceSocket = new FakeViewerSocket($"token={AliceToken}");
        var roomSocket = new FakeViewerSocket($"token={RoomToken}");
        var sharedSocket = new FakeViewerSocket("token=full-token-0123");
        ViewerConnection alice = server.Open(aliceSocket)!;
        ViewerConnection room = server.Open(roomSocket)!;
        server.Open(sharedSocket);
        Assert.True(alice.MayControl);
        Assert.False(room.MayControl);
        Assert.Equal($"Alice Smith ({aliceSocket.RemoteEndPoint})", alice.Name);

        // Alice is removed; the training room may control now, and keeps its connection.
        Rewrite(People(Entry("Training room", "control", RoomToken)));
        Assert.True(people.Check());
        Assert.True(aliceSocket.Disconnected);
        Assert.False(roomSocket.Disconnected);
        Assert.False(sharedSocket.Disconnected);
        Assert.True(room.MayControl);
        server.BroadcastState();
        JsonElement state = roomSocket.NextOfType("state");
        while (!state.GetProperty("remoteControl").GetBoolean())
        {
            state = roomSocket.NextOfType("state"); // the one sent when it connected comes first
        }

        Assert.Equal("control", state.GetProperty("you").GetProperty("role").GetString());

        // Its role goes down again: it is disconnected, and gets back in to watch.
        Rewrite(AliceAndRoom());
        Assert.True(people.Check());
        Assert.True(roomSocket.Disconnected);
        Assert.False(sharedSocket.Disconnected);
        Assert.Equal(1, server.ClientCount);
        Assert.False(server.Open(new FakeViewerSocket($"token={RoomToken}"))!.MayControl);
        Assert.Null(server.Open(new FakeViewerSocket($"token={BobToken}")));
    }

    [Fact]
    public void Someone_removed_from_the_people_file_while_they_connect_is_not_left_connected()
    {
        PeopleFile people = Load(AliceAndRoom());
        StreamServer server = _servers.Create(token: "full-token-0123", people: people);
        Thread? change = null;
        var socket = new FakeViewerSocket($"token={AliceToken}")
        {
            // As her connection is set up, Alice is removed, on another thread, as the file watcher
            // does: given time to finish, unless it has to wait for her to be registered first.
            OnQuery = name =>
            {
                if (name == "select" && change is null)
                {
                    Rewrite(People(Entry("Training room", "view", RoomToken)));
                    change = new Thread(() => people.Check());
                    change.Start();
                    change.Join(TimeSpan.FromMilliseconds(300));
                }
            },
        };

        server.Open(socket);
        Assert.NotNull(change);
        change!.Join();
        Assert.True(socket.Disconnected, "Alice was let in under the list before, and the change to it missed her");
    }

    [Fact]
    public void Two_changes_to_the_people_file_handed_over_in_the_wrong_order_leave_the_last_in_force()
    {
        PeopleFile people = Load(AliceAndRoom()); // the training room may watch
        bool changedBack = false;

        // Subscribed before the server, so it hears of each change first: as the training room is
        // made able to control, the file changes back, and that change is handed over before it.
        people.Changed += (_, after) =>
        {
            if (!changedBack && after.FindByHash(PeopleList.Sha256Of(RoomToken))?.Role == PersonRole.Control)
            {
                changedBack = true;
                Rewrite(AliceAndRoom());
                Assert.True(people.Check());
            }
        };

        StreamServer server = _servers.Create(token: "full-token-0123", people: people);
        var roomSocket = new FakeViewerSocket($"token={RoomToken}");
        ViewerConnection room = server.Open(roomSocket)!;
        Assert.False(room.MayControl);

        Rewrite(People(Entry("Alice Smith", "control", AliceToken), Entry("Training room", "control", RoomToken)));
        Assert.True(people.Check());
        Assert.True(changedBack);
        Assert.False(room.MayControl, "the file says the training room may only watch");
    }

    [Fact]
    public void The_state_tells_each_viewer_its_name_and_role()
    {
        StreamServer server = _servers.Create(token: "full-token-0123", people: Load(AliceAndRoom()));
        var alice = new FakeViewerSocket($"token={AliceToken}");
        var room = new FakeViewerSocket($"token={RoomToken}");
        var shared = new FakeViewerSocket("token=full-token-0123");
        server.Open(alice);
        server.Open(room);
        server.Open(shared);

        JsonElement aliceState = alice.NextOfType("state");
        Assert.True(aliceState.GetProperty("remoteControl").GetBoolean());
        Assert.Equal("Alice Smith", aliceState.GetProperty("you").GetProperty("name").GetString());
        Assert.Equal("control", aliceState.GetProperty("you").GetProperty("role").GetString());

        JsonElement roomState = room.NextOfType("state");
        Assert.False(roomState.GetProperty("remoteControl").GetBoolean());
        Assert.Equal("Training room", roomState.GetProperty("you").GetProperty("name").GetString());
        Assert.Equal("view", roomState.GetProperty("you").GetProperty("role").GetString());

        JsonElement sharedState = shared.NextOfType("state");
        Assert.Equal(JsonValueKind.Null, sharedState.GetProperty("you").GetProperty("name").ValueKind);
        Assert.Equal("control", sharedState.GetProperty("you").GetProperty("role").GetString());

        // Every state after the first says the same.
        server.BroadcastState();
        Assert.Equal("Training room", room.NextOfType("state").GetProperty("you").GetProperty("name").GetString());
    }

    [Fact]
    public void A_pause_over_the_websocket_or_a_post_is_noted_as_coming_from_the_person()
    {
        var control = new FakeRemoteControl();
        PeopleFile people = Load(AliceAndRoom());
        StreamServer server = _servers.Create(control: control, people: people);
        var aliceSocket = new FakeViewerSocket($"token={AliceToken}");
        server.Open(aliceSocket)!.HandleMessage(PauseForPci);
        Assert.Equal(($"Alice Smith (a viewer at {aliceSocket.RemoteEndPoint})", "Alice Smith"), Assert.Single(control.Askers));

        (int status, _) = ControlEndpoint.Decide(PauseForPci, AliceToken, null, "localhost:8081", server.Settings, control, "an HTTP client at 10.1.2.3:4567", ThisPc);
        Assert.Equal(204, status);
        Assert.Equal(("Alice Smith (an HTTP client at 10.1.2.3:4567)", "Alice Smith"), control.Askers.Last());

        // The training room may watch, not ask.
        var roomSocket = new FakeViewerSocket($"token={RoomToken}");
        server.Open(roomSocket)!.HandleMessage("""{"type":"command","target":"recording","action":"pause","id":5}""");
        Assert.Contains("Training room may watch", roomSocket.NextOfType("error").GetProperty("message").GetString());
        (int refused, string? body) = ControlEndpoint.Decide(PauseForPci, RoomToken, null, "localhost:8081", server.Settings, control, "an HTTP client at 10.1.2.3:4567", ThisPc);
        Assert.Equal(403, refused);
        Assert.Contains("Training room may watch", body!);
        Assert.Equal(2, control.Requests.Count);
    }

    [Fact]
    public void The_status_lists_who_is_connected_by_name_and_role()
    {
        StreamServer server = _servers.Create(token: "full-token-0123", people: Load(AliceAndRoom()));
        server.Open(new FakeViewerSocket($"token={AliceToken}"));
        server.Open(new FakeViewerSocket("token=full-token-0123"));

        HealthReport health = HealthEndpoint.Health(server.Control, _ => 100L << 30, server.ConnectedClients);

        Assert.Equal(
            [new ConnectedClient(null, PersonRole.Control), new ConnectedClient("Alice Smith", PersonRole.Control)],
            health.Connected!.OrderBy(client => client.Name));
        JsonElement json = JsonDocument.Parse(ViewerProtocol.Serialize(health)).RootElement;
        Assert.Contains(json.GetProperty("connected").EnumerateArray(), client => client.GetProperty("name").GetString() == "Alice Smith" && client.GetProperty("role").GetString() == "control");
    }

    [Fact]
    public void A_new_token_is_printed_with_the_line_for_the_people_file_which_holds_its_sha256()
    {
        using var output = new StringWriter();

        Assert.Equal(0, NewTokenCommand.Run(output));

        string text = output.ToString();
        string token = TokenLine().Match(text).Groups[1].Value;
        Assert.Equal(22, token.Length); // 128 bits, as the tokens the capture client makes up
        string line = text.Split('\n').Select(part => part.Trim()).Single(part => part.StartsWith('{'));
        Person person = Assert.Single(PeopleList.Parse($$"""{ "people": [ {{line.Replace("<their name>", "Alice Smith")}} ] }""").People);
        Assert.Equal(PeopleList.Sha256Of(token), person.TokenSha256);
        Assert.Equal(PersonRole.View, person.Role);
        Assert.Contains("only this once", text);
    }

    [GeneratedRegex(@"^  ([A-Za-z0-9_-]+)\r?$", RegexOptions.Multiline)]
    private static partial Regex TokenLine();

    private static string Entry(string name, string role, string token) =>
        $$"""{ "name": "{{name}}", "role": "{{role}}", "tokenSha256": "{{PeopleList.Sha256Of(token)}}" }""";

    private static string People(params string[] entries) => $$"""{ "people": [ {{string.Join(", ", entries)}} ] }""";

    private static string AliceAndRoom() => People(Entry("Alice Smith", "control", AliceToken), Entry("Training room", "view", RoomToken));

    private static StreamSettings Settings(PeopleFile people, string? token = null, string? viewToken = null) =>
        new(IPAddress.Loopback, 8081, [], null, H264Profile.Baseline, RemoteControl: true, token, viewToken, People: people);

    private string Write(string json, string name = "people.json")
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>A people file with this JSON, read; disposed of after the test.</summary>
    private PeopleFile Load(string json)
    {
        PeopleFile people = PeopleFile.Load(Write(json));
        _files.Add(people);
        return people;
    }

    /// <summary>Writes the people file again, a second later by its time each time, as an edit an hour later would be.</summary>
    private void Rewrite(string json)
    {
        string path = Write(json);
        _written = _written.AddSeconds(1);
        File.SetLastWriteTimeUtc(path, _written);
    }
}
