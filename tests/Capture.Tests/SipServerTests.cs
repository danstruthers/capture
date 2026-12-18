using Capture.Audio;
using Capture.Output;
using Capture.Phone;
using Capture.Video;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// The capture client against a real SIP server, such as Kamailio with FreeSWITCH and rtpengine,
/// run only when the environment names two accounts on one that may call each other
/// (<see cref="Needs.SipServer"/>; see docs/development.md), and skipped otherwise. Both accounts
/// are capture clients in this process, with stand-ins for their microphones, speakers and
/// screens: CAPTURE_TEST_SIP calls, and CAPTURE_TEST_SIP_OTHER is called.
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class SipServerTests : IDisposable
{
    private readonly TestStreamServers _servers = new();

    public void Dispose() => _servers.Dispose();

    [FactNeeding(Needs.SipServer | Needs.MediaFoundation)]
    public void A_call_through_the_server_goes_both_ways_and_stays_up_through_holds()
    {
        using var caller = new Client(_servers, "CAPTURE_TEST_SIP");
        using var called = new Client(_servers, "CAPTURE_TEST_SIP_OTHER");

        Assert.True(caller.Line.Dial(called.Number));
        WaitUntil(() => called.Line.State.Calls is [{ State: PhoneCallState.Ringing }] || caller.Line.State.LastEnded is not null, "the call to ring");
        Assert.Null(caller.Line.State.LastEnded);
        Assert.Equal(caller.Number, called.Line.State.Calls[0].Number);
        called.Line.Answer();
        WaitUntil(() => caller.IsTalking && called.IsTalking, "the call to be answered");
        Hear(caller, called);
        Hear(called, caller);
        See(caller, called);
        See(called, caller);

        // Each holds the other once, and the sound then goes both ways again.
        foreach ((Client holder, Client held) in new[] { (caller, called), (called, caller) })
        {
            holder.Line.Hold();
            WaitUntil(() => held.Line.State.Calls is [{ HeldByOther: true }], "the hold to be seen");
            holder.Line.Resume();
            WaitUntil(() => held.Line.State.Calls is [{ HeldByOther: false }], "the hold to end");
            Hear(caller, called);
            Hear(called, caller);
        }

        caller.Line.HangUp();
        WaitUntil(() => called.Line.State.Calls.Count == 0 && caller.Line.State.Calls.Count == 0, "the call to end");
        Assert.Equal("hung up", called.Line.State.LastEnded?.Ended);
    }

    [FactNeeding(Needs.SipServer | Needs.MediaFoundation)]
    public void Watching_through_the_server_shows_the_other_its_screen_and_sound()
    {
        using var caller = new Client(_servers, "CAPTURE_TEST_SIP");
        using var watched = new Client(_servers, "CAPTURE_TEST_SIP_OTHER");

        Assert.True(caller.Line.Dial($"*9{watched.Number}"));
        WaitUntil(() => caller.IsTalking || caller.Line.State.LastEnded is not null, "the call to watch to be answered");
        Assert.Null(caller.Line.State.LastEnded);
        WaitUntil(() => watched.Server.Watchers.Count == 1, "the watcher to be named");
        Assert.Contains(caller.Number, watched.Server.Watchers[0].Name);
        Assert.Empty(watched.Line.State.Calls); // it does not ring

        Eventually("the sound to be heard", () =>
        {
            watched.Server.SendAudio(new AudioFrame { Samples = Tone(), Timestamp = watched.NextTime() });
            return caller.Output.Hears(Loud);
        });
        Show(watched.Server, "the screen to be seen", caller);
        Hear(caller, watched);

        caller.Line.HangUp();
        WaitUntil(() => watched.Server.Watchers.Count == 0, "the watcher to leave");
    }

    [FactNeeding(Needs.SipServer)]
    public void A_number_that_does_not_exist_is_refused()
    {
        using var caller = new Client(_servers, "CAPTURE_TEST_SIP");
        Assert.True(caller.Line.Dial("999999999"));
        WaitUntil(() => caller.Line.State.LastEnded is not null, "the call to be refused");
        Assert.StartsWith("4", caller.Line.State.LastEnded!.Ended);
    }

    /// <summary>That what <paramref name="from"/> says is played at <paramref name="to"/>.</summary>
    private static void Hear(Client from, Client to)
    {
        to.Output.Drain();
        Eventually($"{from.Number} to be heard by {to.Number}", () =>
        {
            from.Microphone.Speak(Tone());
            to.Microphone.Speak(new short[PcmFormat.SamplesPerFrame]); // an open line sends, whether or not anyone speaks
            return to.Output.Hears(Loud);
        });
    }

    /// <summary>That the screen <paramref name="from"/> sends in its call is shown at <paramref name="to"/>.</summary>
    private static void See(Client from, Client to)
    {
        from.Line.Screen = "screen1";
        WaitUntil(() => from.Line.State.Current?.Sending == "screen1", "the screen to be sent");
        Show(from.Server, $"{from.Number}'s screen to be seen by {to.Number}", to);
    }

    private static void Show(StreamServer from, string what, Client to)
    {
        List<EncodedVideoFrame> frames = TestH264.Frames(5);
        int sent = 0;
        Eventually(what, () =>
        {
            EncodedVideoFrame frame = frames[sent % frames.Count];
            from.SendVideo("screen1", new EncodedVideoFrame { Data = frame.Data, Timestamp = sent * 400_000L, Duration = 400_000, IsKeyFrame = frame.IsKeyFrame }, VideoEncoding.Reduced);
            sent++;
            return to.Output.HasPicture(TimeSpan.FromMilliseconds(20));
        });
    }

    /// <summary>Does this every 20 ms, as media go, until it says it has happened.</summary>
    private static void Eventually(string what, Func<bool> step)
    {
        DateTime deadline = DateTime.UtcNow + TestTimeouts.Slow;
        while (!step())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Waited too long for {what}.");
            Thread.Sleep(20);
        }
    }

    private static bool Loud(short[] samples) => samples.Max() > 2000;

    private static short[] Tone() =>
        [.. Enumerable.Range(0, PcmFormat.SamplesPerFrame).Select(n => (short)(8000 * Math.Sin(2 * Math.PI * 400 * n / PcmFormat.SampleRate)))];

    /// <summary>A capture client registered with the account an environment variable names.</summary>
    private sealed class Client : IDisposable
    {
        private readonly SipEndpoint _endpoint;
        private long _time;

        public Client(TestStreamServers servers, string variable)
        {
            SipAccount account = SipAccount.Parse(Environment.GetEnvironmentVariable(variable)!) with
            {
                Password = Environment.GetEnvironmentVariable($"{variable}_PASSWORD"),
                TrustsServer = true,
                AuthorityFile = Environment.GetEnvironmentVariable("CAPTURE_TEST_SIP_CA") is { Length: > 0 } file ? file : null,
            };
            Number = account.User;
            Server = servers.Create(token: "sip-server-test-token", mode: Capture.Output.VideoMode.H264, hasAudio: true, talkBack: Output, phone: new PhoneDevices(Output, () => Microphone.Open()));
            _endpoint = new SipEndpoint(account, Server);
            _endpoint.Start();
            WaitUntil(() => _endpoint.IsRegistered || _endpoint.CertificateProblem is not null, $"{Number} to register");
            Assert.Null(_endpoint.CertificateProblem);
        }

        public string Number { get; }

        public StreamServer Server { get; }

        public FakeTalkBackOutput Output { get; } = new();

        public FakeMicrophone Microphone { get; } = new();

        public PhoneLine Line => _endpoint.Line;

        public bool IsTalking => Line.State.Calls is [{ State: PhoneCallState.Connected }] && Microphone.IsOpen;

        public long NextTime() => _time += PcmFormat.FrameDuration;

        public void Dispose() => _endpoint.Dispose();
    }
}
