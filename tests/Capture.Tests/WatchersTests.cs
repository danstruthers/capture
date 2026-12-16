using Capture.Output;
using Capture.TalkBack;
using SIPSorcery.SIP;

namespace Capture.Tests;

/// <summary>
/// Who is watching, as the person at this PC is shown them (R36): each viewer's name, from the SIP
/// server's <see cref="SipEndpoint.ViewerHeader"/> when it can be believed, and how they watch
/// (<see cref="ViewerNames"/>, <see cref="StreamServer.Watchers"/>, the console window's title).
/// </summary>
public sealed class WatchersTests : IDisposable
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly TestStreamServers _servers = new();

    public void Dispose() => _servers.Dispose();

    [Theory]
    [InlineData("Ada%20Admin", "Ada Admin")]
    [InlineData("Front%20desk%20(400001)", "Front desk (400001)")]
    [InlineData("Zo%C3%AB%20%E6%9D%8E%20%F0%9F%98%80", "Zoë 李 😀")]
    [InlineData("AZaz09-_~!*'()", "AZaz09-_~!*'()")]
    [InlineData("J.%20Smith", "J. Smith")] // encodeURIComponent leaves a dot as it is
    [InlineData("%3Cb%3EBold%3C%2Fb%3E%20%26amp%3B", "<b>Bold</b> &amp;")] // plain text, whatever it looks like
    [InlineData("Ada%0D%0AAdmin", "Ada Admin")] // a line break is a space: always one line
    [InlineData("%20%20Ada%09%09Admin%20", "Ada Admin")]
    [InlineData("Ada%E2%80%AE%E2%80%8BAdmin", "AdaAdmin")] // no right-to-left override to turn it round, nothing unseen
    public void A_viewers_name_is_the_header_percent_decoded_on_one_line(string header, string name)
    {
        Assert.Equal(name, ViewerNames.Decode(header));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("%20%0A%09")] // nothing but spaces
    [InlineData("Ada Admin")] // a space as it is: not encoded
    [InlineData("Ada+Admin")]
    [InlineData("<b>")]
    [InlineData("Ada,Bob")] // two headers in one
    [InlineData("%")]
    [InlineData("%2")]
    [InlineData("%zz")]
    [InlineData("%C3")] // half a character
    [InlineData("%FF%FE")] // not UTF-8
    [InlineData("%C0%AF")] // an overlong '/'
    [InlineData("%ED%A0%80")] // half of a surrogate pair
    public void A_missing_empty_or_malformed_header_gives_no_name(string? header)
    {
        Assert.Null(ViewerNames.Decode(header));
    }

    [Fact]
    public void A_long_name_is_cut_between_characters_and_a_huge_header_is_not_read()
    {
        string cut = ViewerNames.Decode(string.Concat(Enumerable.Repeat("Ab", 150)))!;
        Assert.Equal(ViewerNames.MaxLength, cut.Length);
        Assert.Equal(string.Concat(Enumerable.Repeat("Ab", 150))[..(ViewerNames.MaxLength - 1)] + "…", cut);

        // "😀" is two UTF-16 units: never half of one.
        string emoji = ViewerNames.Decode(new string('x', ViewerNames.MaxLength - 2) + "%F0%9F%98%80%F0%9F%98%80")!;
        Assert.True(emoji.Length <= ViewerNames.MaxLength, emoji);
        Assert.EndsWith("…", emoji);
        Assert.DoesNotContain(emoji, char.IsSurrogate);

        Assert.Null(ViewerNames.Decode(new string('x', ViewerNames.MaxHeaderLength + 1)));
        Assert.Equal(ViewerNames.MaxLength, ViewerNames.Clean(new string('y', 5000))!.Length);
    }

    [Fact]
    public void A_calls_viewer_is_named_by_the_server_if_it_is_believed_else_by_the_callers_sip_user_else_someone()
    {
        const string From = "<sip:400001@10.0.0.2>";
        const string Named = "X-Capture-Viewer: Front%20desk%20(400001)";
        Assert.Equal("Front desk (400001)", ViewerNames.ForCall(Invite(From, Named), headerTrusted: true));
        Assert.Equal("Ada Admin", ViewerNames.ForCall(Invite(From, "x-capture-viewer:   Ada%20Admin "), headerTrusted: true));

        // Not from a server trusted to say (no --sip-trust): the caller's own SIP user.
        Assert.Equal("400001", ViewerNames.ForCall(Invite(From, Named), headerTrusted: false));

        // No header (a phone before the admin UI names it), an empty or malformed one, or two of them
        // (which did the server add?): the caller's SIP user, never the display name it gave itself.
        Assert.Equal("400001", ViewerNames.ForCall(Invite("\"The boss\" <sip:400001@10.0.0.2>"), headerTrusted: true));
        Assert.Equal("400001", ViewerNames.ForCall(Invite(From, "X-Capture-Viewer:"), headerTrusted: true));
        Assert.Equal("400001", ViewerNames.ForCall(Invite(From, "X-Capture-Viewer: Front desk"), headerTrusted: true));
        Assert.Equal("400001", ViewerNames.ForCall(Invite(From, "X-Capture-Viewer: Ada%20Admin", "X-Capture-Viewer: Mallory"), headerTrusted: true));

        // Without a SIP user either: someone.
        Assert.Equal(ViewerNames.Someone, ViewerNames.ForCall(Invite("<sip:10.0.0.2>"), headerTrusted: true));
        Assert.Equal("Someone", ViewerNames.Someone);
    }

    [Fact]
    public void The_server_lists_who_is_being_sent_media_in_the_order_they_came()
    {
        StreamServer server = _servers.Create(); // JPEG pictures, streaming, no token
        var first = new FakeViewerSocket();
        ViewerConnection one = server.Open(first)!;
        ViewerConnection two = server.Open(new FakeViewerSocket { CallerName = "Ada Admin" })!; // a viewer page calling through a SIP server
        server.Open(new FakeViewerSocket { CallerName = "Someone" }, ClientIdentity.Of(new Person("Alice Smith", PersonRole.View, Hash))); // a person's token says more than the call

        string address = first.RemoteEndPoint[..first.RemoteEndPoint.LastIndexOf(':')];
        Assert.Equal([address, "Ada Admin", "Alice Smith"], server.Watchers.Select(watcher => watcher.Name));
        Assert.All(server.Watchers, watcher => Assert.Equal(ViewerKind.Browser, watcher.Kind));
        Assert.Equal(server.ViewerCount, server.Watchers.Count);
        long[] ids = [.. server.Watchers.Select(watcher => watcher.Id)];
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Contains("Ada Admin", two.Name); // and the log names them so

        // One that takes nothing (no stream, and there is no sound) is connected, not watching.
        one.HandleMessage("""{"type":"select","sources":[],"audio":false}""");
        Assert.Equal(["Ada Admin", "Alice Smith"], server.Watchers.Select(watcher => watcher.Name));

        // While streaming is stopped nobody is watching; when it starts again, the same viewers are, by the same ids.
        server.StopStreaming();
        Assert.Empty(server.Watchers);
        server.StartStreaming();
        Assert.Equal(ids[1..], server.Watchers.Select(watcher => watcher.Id));

        two.Close("test");
        Assert.True(SpinWait.SpinUntil(() => server.Watchers.Count == 1, TestTimeouts.Brief), "the viewer that left is still listed");
        Assert.Equal("Alice Smith", Assert.Single(server.Watchers).Name);
    }

    [Fact]
    public void The_console_windows_title_names_each_viewer_and_how_they_watch()
    {
        Watcher ada = new(1, "Ada Admin", ViewerKind.Browser);
        Watcher desk = new(2, "Front desk (400001)", ViewerKind.Phone);
        Assert.Equal("Ada Admin in a browser", ada.Describe());
        Assert.Equal("Front desk (400001) on a phone", desk.Describe());

        Assert.Equal("capture: recording", ConsolePresence.Title(RecordingState.Recording, null, null, 0, PrivacyInfo.None)); // no server
        Assert.Equal("capture: recording · nobody watching", ConsolePresence.Title(RecordingState.Recording, null, [], 0, PrivacyInfo.None));
        Assert.Equal(
            "capture: recording paused (PCI) · 1 watching: Ada Admin in a browser",
            ConsolePresence.Title(RecordingState.Paused, PauseReason.Pci, [ada], 0, PrivacyInfo.None));
        Assert.Equal(
            "capture: not recording · 2 watching: Ada Admin in a browser, Front desk (400001) on a phone · camera on",
            ConsolePresence.Title(RecordingState.Stopped, null, [ada, desk], 1, PrivacyInfo.None));
        Assert.Equal(
            "capture: not recording · 1 watching: Ada Admin in a browser (talking back, muted)",
            ConsolePresence.Title(RecordingState.Stopped, null, [ada with { TalkingBack = new(1, Sound: true, Video: false, Muted: true, VideoHidden: false) }], 0, PrivacyInfo.None));
    }

    [Fact]
    public void What_the_person_at_the_pc_is_shown_changes_only_when_who_watches_does()
    {
        var before = new PresenceState(RecordingState.Recording, null, [new Watcher(1, "Ada Admin", ViewerKind.Browser)], 0);
        var same = new PresenceState(RecordingState.Recording, null, [new Watcher(1, "Ada Admin", ViewerKind.Browser)], 0);
        Assert.Equal(before, same);
        Assert.Equal(before.GetHashCode(), same.GetHashCode());
        Assert.Equal(1, before.Viewers);
        Assert.NotEqual(before, same with { Watchers = [new Watcher(2, "Ada Admin", ViewerKind.Browser)] });
        Assert.NotEqual(before, same with { Watchers = [] });
        Assert.NotEqual(before, same with { Watchers = null });
        Assert.Null((same with { Watchers = null }).Viewers);
    }

    /// <summary>An INVITE from <paramref name="from"/> (a From header's value, without its tag), with these headers besides.</summary>
    private static SIPRequest Invite(string from, params string[] headers) =>
        SIPRequest.ParseSIPRequest(
            "INVITE sip:capture@127.0.0.1 SIP/2.0\r\n" +
            "Via: SIP/2.0/TCP 127.0.0.1:5060;branch=z9hG4bK-test\r\n" +
            $"From: {from};tag=1234\r\n" +
            "To: <sip:capture@127.0.0.1>\r\n" +
            "Call-ID: watchers-test\r\n" +
            "CSeq: 1 INVITE\r\n" +
            string.Concat(headers.Select(header => header + "\r\n")) +
            "Content-Length: 0\r\n\r\n");
}
