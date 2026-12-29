using System.Collections.Concurrent;
using System.Diagnostics;
using Capture.Audio;
using Capture.Output;
using Capture.Phone;
using Capture.Video;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorceryMedia.Abstractions;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// The capture client as a phone (<see cref="PhoneLine"/>): calls from the SIP server that are not
/// to watch ring at this PC, and are answered, declined, held and hung up from the phone window;
/// calls it places go through the server from its own number. The far ends are SIPSorcery user
/// agents behind a stand-in server (<see cref="StandInPhone"/>, <see cref="StandInCallee"/>).
/// </summary>
[Collection(StandInBrowserCollection.Name)]
public sealed class PhoneLineTests : IDisposable
{
    private const string Token = "sip-test-token-1";

    private readonly TestStreamServers _servers = new();
    private readonly StandInRegistrar _registrar = new();
    private readonly FakeTalkBackOutput _output = new();
    private readonly FakeMicrophone _microphone = new();

    public void Dispose()
    {
        _servers.Dispose();
        _registrar.Dispose();
    }

    [Theory]
    [InlineData("400002", "400002")]
    [InlineData(" 400 002 ", "400002")]
    [InlineData("(400) 002-0000", "4000020000")]
    [InlineData("*9 400001", "*9400001")]
    [InlineData("0", "0")]
    [InlineData("*60", "*60")]
    [InlineData("911", "911")]
    [InlineData("12#", "12#")]
    public void A_number_dialed_is_its_digits_stars_and_hashes(string typed, string dialed) =>
        Assert.Equal(dialed, DialString.Clean(typed));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("call me")]
    [InlineData("400002@example.com")]
    [InlineData("+14155550100")]
    public void Anything_else_is_not_a_number(string typed) => Assert.Null(DialString.Clean(typed));

    [Fact]
    public void A_number_goes_in_a_sip_address_with_its_hash_escaped_and_each_key_is_a_telephone_event()
    {
        Assert.Equal("12%23", DialString.UserPart("12#"));
        Assert.Equal("*9400001", DialString.UserPart("*9400001"));
        Assert.Equal([0, 9, 10, 11], new[] { '0', '9', '*', '#' }.Select(key => (int)DialString.EventOf(key)!.Value));
        Assert.Null(DialString.EventOf('A'));
    }

    [Fact]
    public async Task Trusting_the_server_a_call_not_marked_to_watch_rings_and_once_answered_goes_both_ways()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        Assert.True(line.State.Registered);
        Assert.Equal("capture", line.State.Number);

        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null, displayName: "Front desk");

        // It rings: the caller hears 180, the PC rings, and nobody watches.
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
        PhoneCallInfo ringing = Assert.Single(line.State.Calls);
        Assert.Equal((true, "400001", "Front desk"), (ringing.Incoming, ringing.Number, ringing.Name));
        WaitUntil(() => caller.Progress == SIPResponseStatusCodesEnum.Ringing, "the caller to hear it ring");
        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(PhoneLine.ToneCaller).Length);
        Assert.Equal(0, server.ClientCount);
        Assert.False(_microphone.IsOpen);

        line.Answer();
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Connected }], "the call to be answered");
        long id = line.State.Calls[0].Id;
        Assert.Empty(server.Watchers);

        // This PC's microphone goes to the caller, in the codec agreed (all it takes is G.711 mu-law).
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        _microphone.Speak(Tone(440));
        RTPPacket spoken = caller.NextPacket(SDPMediaTypesEnum.audio);
        Assert.Equal(0, spoken.Header.PayloadType);
        Assert.Equal(160, spoken.Payload.Length);

        // The caller's sound and camera are played and shown here.
        for (int i = 0; i < 3; i++)
        {
            caller.SendAudio([.. Enumerable.Repeat(SIPSorcery.Media.MuLawEncoder.LinearToMuLawSample(2000), 160)]);
        }

        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(id).Length);
        foreach (EncodedVideoFrame frame in TestH264.Frames(5))
        {
            caller.SendVideo(frame.Data);
        }

        (long shownFor, string name, DecodedPicture picture) = _output.NextPicture();
        Assert.Equal((id, "Front desk"), (shownFor, name));
        Assert.Equal((TestFrames.Width, TestFrames.Height), (picture.Width, picture.Height));

        caller.HangUp();
        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
        Assert.Equal("400001 hung up", line.State.LastEnded?.Ended is { } why ? $"400001 {why}" : null);
        WaitUntil(() => !_microphone.IsOpen, "the microphone to close");
        Assert.Contains(id, _output.Closed);
        Assert.Equal(0, endpoint.CallCount);
    }

    /// <summary>
    /// A call from a browser phone through FreeSWITCH: Opus and H.264 both went by 102, each on its
    /// own port, and the camera was played as if it were sound (noise).
    /// </summary>
    [Fact]
    public async Task A_caller_whose_sound_and_video_go_by_the_same_number_is_heard_and_seen_not_seen_as_noise()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var caller = new StandInPhone(
            _registrar,
            from: "400001",
            formats: [new AudioFormat(AudioCodecsEnum.OPUS, 102, 48000, 2, "useinbandfec=1"), new AudioFormat(SDPWellKnownMediaFormatsEnum.G722)],
            videoFormat: 102);
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
        line.Answer();
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Connected }], "the call to be answered");
        long id = line.State.Calls[0].Id;
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        _output.Drain(); // the ring

        // Its camera alone: shown, and nothing of it is played.
        foreach (EncodedVideoFrame frame in TestH264.Frames(5))
        {
            caller.SendVideo(frame.Data);
        }

        Assert.Equal(id, _output.NextPicture().Caller);
        Assert.False(_output.HasSound);

        // Its sound goes by a number of its own: G.722, both ways.
        caller.SendAudio(new byte[160]);
        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(id).Length);
        _microphone.Speak(Tone(440));
        Assert.Equal(9, caller.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
    }

    [Fact]
    public async Task A_caller_with_one_number_for_its_only_sound_and_only_video_is_heard_without_video()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var caller = new StandInPhone(_registrar, from: "400001", formats: [new AudioFormat(AudioCodecsEnum.OPUS, 96, 48000, 2, "useinbandfec=1")], videoFormat: 96);
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
        line.Answer();
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        _microphone.Speak(Tone(440));
        Assert.Equal(96, caller.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
        Assert.Equal(0, caller.Answer!.Media.Single(media => media.Media == SDPMediaTypesEnum.video).Port);
    }

    [Fact]
    public async Task With_do_not_disturb_phone_calls_are_busy_and_calls_to_watch_still_go_through()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        line.DoNotDisturb = true;
        Assert.True(line.State.DoNotDisturb);

        using (var caller = new StandInPhone(_registrar, video: false, from: "400001"))
        {
            Assert.False(caller.Call(token: null));
            Assert.Equal(SIPResponseStatusCodesEnum.BusyHere, caller.FailureStatus);
        }

        Assert.Empty(line.State.Calls);
        Assert.Equal("400001", line.State.LastEnded?.Number);
        Assert.Equal("not answered: do not disturb", line.State.LastEnded?.Ended);

        using (var watcher = new StandInPhone(_registrar, video: false, from: "400002"))
        {
            Assert.True(watcher.Call(token: null, watch: true), watcher.Failure);
            WaitUntil(() => server.ClientCount == 1, "the phone to watch");
            Assert.Empty(line.State.Calls);
        }

        WaitUntil(() => server.ClientCount == 0, "the phone to stop watching");
        line.DoNotDisturb = false;
        using var later = new StandInPhone(_registrar, video: false, from: "400003");
        Task<bool> answered = later.CallAsync(token: null);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring again");
        line.Decline();
        Assert.False(await answered);
    }

    [Fact]
    public async Task Declining_a_call_says_busy_and_a_caller_who_gives_up_leaves_a_missed_call()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;

        using (var caller = new StandInPhone(_registrar, video: false, from: "400001"))
        {
            Task<bool> answered = caller.CallAsync(token: null);
            WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
            line.Decline();
            Assert.False(await answered);
            Assert.Equal(SIPResponseStatusCodesEnum.BusyHere, caller.FailureStatus);
        }

        Assert.Empty(line.State.Calls);
        Assert.Equal("declined", line.State.LastEnded?.Ended);

        using (var caller = new StandInPhone(_registrar, video: false, from: "400002"))
        {
            _ = caller.CallAsync(token: null);
            WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
            caller.Cancel();
            WaitUntil(() => line.State.Calls.Count == 0, "the call to stop ringing");
        }

        Assert.Equal(("400002", "missed"), (line.State.LastEnded?.Number, line.State.LastEnded?.Ended));
        WaitUntil(() => _output.Silenced.Contains(PhoneLine.ToneCaller), "the ring to stop");
        Assert.Equal(0, endpoint.CallCount);
    }

    [Fact]
    public void Dialing_calls_the_number_through_the_server_from_its_own_number_and_answers_its_challenge()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server, password: "secret-1");
        PhoneLine line = endpoint.Line;
        using var callee = new StandInCallee(_registrar);

        Assert.True(line.Dial(" 400 002"));
        SIPRequest invite = WaitForInvite(callee);
        Assert.Equal(1, callee.Challenges);
        Assert.Equal("400002", invite.URI.User);
        Assert.Equal("capture", invite.Header.From.FromURI.User);
        SIPAuthorisationDigest digest = Assert.Single(invite.Header.AuthenticationHeaders).SIPDigest;
        Assert.Equal(("capture", StandInCallee.Realm), (digest.Username, digest.Realm));

        // Its offer: G.722 first, then G.711 and Opus, with telephone events; H.264 in packetization mode 1.
        SDPMediaAnnouncement audio = callee.Offer!.Media.Single(media => media.Media == SDPMediaTypesEnum.audio);
        Assert.Equal("G722", audio.MediaFormats.Values.First().Name());
        Assert.Contains(audio.MediaFormats.Values, format => format.Name() == "PCMU");
        Assert.Contains(audio.MediaFormats.Values, format => format.Name()?.Equals("telephone-event", StringComparison.OrdinalIgnoreCase) == true);
        SDPMediaAnnouncement video = callee.Offer.Media.Single(media => media.Media == SDPMediaTypesEnum.video);
        Assert.Contains("packetization-mode=1", video.MediaFormats.Values.Single(format => format.Name() == "H264").Fmtp);

        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Calling, Incoming: false, Number: "400002" }], "the call to be placed");
        callee.Ring();
        WaitUntil(() => line.State.Calls is [{ Alerting: true }], "the call to ring at the far end");
        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(PhoneLine.ToneCaller).Length); // ringback, as it sends no sound of its own

        callee.Answer();
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Connected }], "the call to be answered");
        WaitUntil(() => _microphone.IsOpen, "the microphone to open");
        _microphone.Speak(Tone(440));
        Assert.Equal(0, callee.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);

        line.HangUp();
        WaitUntil(() => callee.HungUp, "the far end to be hung up on");
        WaitUntil(() => line.State.Calls.Count == 0 && endpoint.CallCount == 0, "the call to end");
        Assert.Equal("hung up", line.State.LastEnded?.Ended);
    }

    [Fact]
    public void Early_media_is_heard_before_the_answer_and_a_refused_call_says_why()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var callee = new StandInCallee(_registrar, video: false);

        Assert.True(line.Dial("5551234"));
        callee.EarlyMedia();
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Calling, Alerting: true }], "the call's early media");
        long id = line.State.Calls[0].Id;

        // The announcement is played, before any answer; no ringback over it.
        for (int i = 0; i < 3; i++)
        {
            callee.SendAudio([.. Enumerable.Repeat(SIPSorcery.Media.MuLawEncoder.LinearToMuLawSample(3000), 160)]);
        }

        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(id).Length);
        Assert.False(_microphone.IsOpen);

        callee.Refuse(SIPResponseStatusCodesEnum.NotFound, "Not Found");
        WaitUntil(() => line.State.Calls.Count == 0, "the call to fail");
        Assert.Equal(("5551234", "404 Not Found"), (line.State.LastEnded?.Number, line.State.LastEnded?.Ended));
        Assert.Equal(0, endpoint.CallCount);
    }

    // Each of these ended the capture client, recordings and all, until SIPSorcery 10.0.22.
    [Theory]
    [InlineData("m=audio 9 RTP/AVP 0", "a=rtpmap:128 opus/48000/2")] // a payload type RTP has no room for
    [InlineData("m=audio-1 9 RTP/AVP 0", "a=sendrecv")] // a medium there is none of
    [InlineData("m=audio 4294967296 RTP/AVP 0", "a=sendrecv")] // a port there is none of
    public void An_answer_that_makes_no_sense_costs_that_call_at_most(string medium, string attribute)
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;

        using (var callee = new StandInCallee(_registrar))
        {
            Assert.True(line.Dial("400002"));
            callee.AnswerWith($"v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\n{medium}\r\n{attribute}\r\n");
            WaitUntil(() => line.State.Calls is [] or [{ State: PhoneCallState.Connected }], "the answer to be taken or refused");
            line.HangUp(); // if what made sense in it was enough for a call
            WaitUntil(() => line.State.Calls.Count == 0 && endpoint.CallCount == 0, "the call to end");
        }

        using var next = new StandInCallee(_registrar);
        Assert.True(line.Dial("400003"));
        next.Answer();
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Connected, Number: "400003" }], "the next call to be answered");
    }

    [Fact]
    public void Hanging_up_before_the_answer_cancels_the_call_and_nothing_is_dialed_without_a_number()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var callee = new StandInCallee(_registrar, challenge: false);

        Assert.False(line.Dial("not a number"));
        Assert.Empty(line.State.Calls);

        Assert.True(line.Dial("400002"));
        callee.Ring();
        WaitUntil(() => line.State.Calls is [{ Alerting: true }], "the far end to ring");
        line.HangUp();
        WaitUntil(() => callee.Cancelled, "the call to be cancelled");
        WaitUntil(() => line.State.Calls.Count == 0 && endpoint.CallCount == 0, "the call to end");
        Assert.Equal("cancelled", line.State.LastEnded?.Ended);
    }

    [Fact]
    public void Hold_and_resume_go_as_reinvites_and_nothing_is_sent_while_held()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var caller = Answered(line, "400001");

        line.Hold();
        WaitUntil(() => caller.Held, "the caller to be put on hold");
        Assert.True(line.State.Calls[0].OnHold);
        _microphone.Speak(Tone(440));
        Assert.False(caller.Receives(SDPMediaTypesEnum.audio, TimeSpan.FromMilliseconds(300)));

        line.Resume();
        WaitUntil(() => !caller.Held, "the caller to be taken off hold");
        Assert.False(line.State.Calls[0].OnHold);
        caller.Drain();
        _microphone.Speak(Tone(440));
        Assert.Equal(0, caller.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
    }

    /// <summary>
    /// What the caller ends up as is what counts, not how often it was held on the way: changes asked
    /// for while one is under way go as one, with the last of them.
    /// </summary>
    [Fact]
    public void A_call_resumed_before_the_hold_is_answered_is_resumed_and_the_other_way_round()
    {
        using SipEndpoint endpoint = Start(Server());
        PhoneLine line = endpoint.Line;
        using var caller = Answered(line, "400001");

        for (int i = 1; i <= 5; i++)
        {
            // The far end's answer to the hold comes after the resume was asked for.
            line.Hold();
            line.Resume();
            StaysHeld(false, $"the caller to be taken off hold ({i})");

            line.Hold();
            WaitUntil(() => caller.Held, "the caller to be put on hold");
            line.Resume();
            line.Hold();
            StaysHeld(true, $"the caller to be put back on hold ({i})");
            line.Resume();
            StaysHeld(false, $"the caller to be taken off hold again ({i})");
        }

        _microphone.Speak(Tone(440));
        Assert.Equal(0, caller.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);

        void StaysHeld(bool held, string what)
        {
            var since = Stopwatch.StartNew();
            WaitUntil(
                () =>
                {
                    if (caller.Held != held)
                    {
                        since.Restart();
                    }

                    return since.ElapsedMilliseconds > 100;
                },
                what);
        }
    }

    [Fact]
    public void The_other_side_holding_the_call_is_shown_and_nothing_is_sent_to_it()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var caller = Answered(line, "400001");

        caller.Hold(true);
        WaitUntil(() => line.State.Calls is [{ HeldByOther: true }], "the hold to be seen");
        caller.Drain();
        _microphone.Speak(Tone(440));
        Assert.False(caller.Receives(SDPMediaTypesEnum.audio, TimeSpan.FromMilliseconds(300)));

        caller.Hold(false);
        WaitUntil(() => line.State.Calls is [{ HeldByOther: false }], "the hold to end");
        _microphone.Speak(Tone(440));
        Assert.Equal(0, caller.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
    }

    [Fact]
    public void Keys_pressed_in_a_call_go_as_telephone_events()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var caller = Answered(line, "400001");

        foreach (char key in "1*#")
        {
            line.SendDigit(key);
        }

        byte[] received = [.. Enumerable.Range(0, 3).Select(_ => caller.Tones.TryTake(out byte tone, TestTimeouts.Patience) ? tone : (byte)255)];
        Assert.Equal(new byte[] { 1, 10, 11 }, received);
    }

    [Fact]
    public void Muted_the_microphone_sends_silence()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var caller = Answered(line, "400001");

        line.Muted = true;
        Assert.True(line.State.Muted);
        caller.Drain();
        _microphone.Speak(Tone(440));
        RTPPacket packet = caller.NextPacket(SDPMediaTypesEnum.audio);
        Assert.All(packet.Payload, sample => Assert.Equal(SIPSorcery.Media.MuLawEncoder.LinearToMuLawSample(0), sample));
    }

    [Fact]
    public async Task A_second_call_waits_answering_it_holds_the_first_and_a_third_is_busy()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var first = Answered(line, "400001");

        using var second = new StandInPhone(_registrar, video: false, from: "400002");
        Task<bool> secondAnswered = second.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 2 && line.State.Calls[1].State == PhoneCallState.Ringing, "the second call to wait");
        Assert.Equal(PcmFormat.SamplesPerFrame, _output.NextSoundFrom(PhoneLine.ToneCaller).Length); // the call waiting tone

        using (var third = new StandInPhone(_registrar, video: false, from: "400003"))
        {
            Assert.False(third.Call(token: null));
            Assert.Equal(SIPResponseStatusCodesEnum.BusyHere, third.FailureStatus);
        }

        line.Answer();
        Assert.True(await secondAnswered, second.Failure);
        WaitUntil(() => first.Held, "the first call to be held");
        WaitUntil(() => line.State.Calls is [{ OnHold: true, Number: "400001" }, { State: PhoneCallState.Connected, OnHold: false, Number: "400002" }], "the second call to be answered");

        // The microphone goes to the second call only.
        first.Drain();
        _microphone.Speak(Tone(440));
        Assert.Equal(0, second.NextPacket(SDPMediaTypesEnum.audio).Header.PayloadType);
        Assert.False(first.Receives(SDPMediaTypesEnum.audio, TimeSpan.FromMilliseconds(300)));

        // Hanging it up leaves the first on hold, to be resumed.
        line.HangUp();
        WaitUntil(() => line.State.Calls is [{ OnHold: true, Number: "400001" }], "the second call to end");
        line.Resume();
        WaitUntil(() => !first.Held, "the first call to be resumed");
    }

    [Fact]
    public void Call_for_help_calls_the_help_line_and_holds_a_call_that_is_up()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using StandInPhone caller = Answered(line, "400001");
        using var helpLine = new StandInCallee(_registrar);

        // The server sends 0 to the help line of the capture client's group: an ordinary call, as dialing 0 is.
        Assert.True(line.CallForHelp());
        helpLine.Arrived();
        Assert.Equal(PhoneLine.HelpLine, helpLine.Invite!.URI.User);
        Assert.Equal("0", PhoneLine.HelpLine);
        WaitUntil(() => caller.Held, "the call that was up to be held");

        helpLine.Answer();
        WaitUntil(() => line.State.Current is { Number: "0", State: PhoneCallState.Connected }, "the help line to answer");
        Assert.True(line.State.Calls.Single(call => call.Number == "400001").OnHold);

        // Not while every line is in use.
        Assert.False(line.CallForHelp());
        line.HangUp();
        WaitUntil(() => helpLine.HungUp, "the help line to be hung up on");
    }

    [Fact]
    public async Task Declining_a_waiting_call_says_busy_and_leaves_the_first_as_it_was()
    {
        StreamServer server = Server();
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var first = Answered(line, "400001");

        using var second = new StandInPhone(_registrar, video: false, from: "400002");
        Task<bool> secondAnswered = second.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 2, "the second call to wait");
        line.Decline();
        Assert.False(await secondAnswered);
        Assert.Equal(SIPResponseStatusCodesEnum.BusyHere, second.FailureStatus);
        Assert.True(line.State.Calls is [{ State: PhoneCallState.Connected, OnHold: false, Number: "400001" }]);
        Assert.False(first.Held);
    }

    [Fact]
    public async Task A_call_sends_the_camera_from_its_live_encoder_or_a_screen_instead()
    {
        StreamServer server = Server();
        server.SetSources([TestFrames.Stream("screen1", 1), TestFrames.Stream("screen2", 2), TestFrames.Stream("camera", 3)]);
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        Assert.Equal("camera", line.State.Camera);
        Assert.Equal(["screen1", "screen2"], line.State.Screens);

        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 1, "the call to ring");
        Assert.False(server.WantsH264("camera")); // not before it is answered
        line.Answer();
        Assert.True(await answered, caller.Failure);

        // The camera, from its live encoder at a phone's bit rate, from a key frame on.
        WaitUntil(() => server.WantsH264("camera"), "the camera to be wanted");
        Assert.Equal(SipPhoneCall.VideoBitrateBps, server.LiveTargets()["camera"]);
        Assert.Equal("camera", line.State.Calls[0].Sending);
        Assert.Equal(0, server.ViewerCount); // a call is not a viewer
        // What is sent goes to the window's preview too: the stream sent, and nothing else.
        var sent = new List<string>();
        line.VideoSent += (source, _) => { lock (sent) { sent.Add(source); } };
        byte[] key = [0x65, 0x88, 0x01, 0x02];
        server.SendVideo("screen1", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, [0x65, 0x88, 0xEE]), Timestamp = 0, Duration = 1, IsKeyFrame = true }, VideoEncoding.Reduced);
        server.SendVideo("camera", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, key), Timestamp = 1, Duration = 1, IsKeyFrame = true }, VideoEncoding.Reduced);
        Assert.Equal(7, caller.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);
        Assert.Equal(8, caller.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);
        Assert.Equal(key, caller.NextPacket(SDPMediaTypesEnum.video).Payload);

        lock (sent)
        {
            Assert.Equal(["camera"], sent);
        }

        // A screen instead, and back.
        line.Screen = "screen2";
        WaitUntil(() => server.WantsH264("screen2") && !server.WantsH264("camera"), "the screen to be sent instead");
        Assert.Equal("screen2", line.State.Calls[0].Sending);
        caller.Drain();
        server.SendVideo("screen2", new EncodedVideoFrame { Data = TestNals.AccessUnit(TestNals.Sps, TestNals.Pps, key), Timestamp = 2, Duration = 1, IsKeyFrame = true }, VideoEncoding.Reduced);
        Assert.Equal(7, caller.NextPacket(SDPMediaTypesEnum.video).Payload[0] & 0x1F);
        line.Screen = null;
        WaitUntil(() => server.WantsH264("camera") && !server.WantsH264("screen2"), "the camera to be sent again");

        // Camera off: no video at all.
        line.CameraOff = true;
        WaitUntil(() => !server.WantsH264("camera"), "the camera to be let go");
        Assert.Null(line.State.Calls[0].Sending);
        Assert.Empty(server.LiveTargets());

        caller.HangUp();
        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
    }

    [Fact]
    public async Task A_call_with_no_camera_on_switches_one_on_and_off_again_a_moment_after_it_stops_sending_it()
    {
        var clock = new ManualClock();
        var camera = new FakePhoneCamera();
        StreamServer server = Server(camera, clock);
        server.SetSources([TestFrames.Stream("screen1", 1)]);
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        Assert.Null(line.State.Camera);
        Assert.True(line.State.CanTurnCameraOn);

        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 1, "the call to ring");
        Assert.Equal(0, camera.TurnedOnTimes); // not for a call that only rings
        line.Answer();
        Assert.True(await answered, caller.Failure);

        // Answered: a camera is switched on, and sent.
        WaitUntil(() => line.State.Calls[0].Sending == "camera", "the camera to be switched on and sent");
        Assert.Equal(1, camera.TurnedOnTimes);
        Assert.True(line.State.CameraForCalls);
        Assert.True(server.WantsH264("camera"));

        // Held, then resumed within the moment: it stays on.
        line.Hold();
        Assert.Null(line.State.Calls[0].Sending);
        clock.Advance(TimeSpan.FromSeconds(2));
        line.Tick();
        line.Resume();
        WaitUntil(() => line.State.Calls[0].Sending == "camera", "the camera to be sent again");
        clock.Advance(TimeSpan.FromSeconds(10));
        line.Tick();
        Assert.Equal((1, 0), (camera.TurnedOnTimes, camera.TurnedOffTimes));

        // Camera off: switched off once the moment is over.
        line.CameraOff = true;
        Assert.Null(line.State.Calls[0].Sending);
        clock.Advance(TimeSpan.FromSeconds(2));
        line.Tick();
        Assert.Equal(0, camera.TurnedOffTimes);
        clock.Advance(TimeSpan.FromSeconds(1));
        line.Tick();
        WaitUntil(() => camera.TurnedOffTimes == 1 && line.State.Camera is null, "the camera to be switched off");
        Assert.False(line.State.CameraForCalls);

        // Camera on: switched on again. A screen instead: off again. Back to the camera: on.
        line.CameraOff = false;
        WaitUntil(() => camera.TurnedOnTimes == 2 && line.State.Calls[0].Sending == "camera", "the camera to be switched on again");
        line.Screen = "screen1";
        Assert.Equal("screen1", line.State.Calls[0].Sending);
        clock.Advance(TimeSpan.FromSeconds(3));
        line.Tick();
        WaitUntil(() => camera.TurnedOffTimes == 2, "the camera to be switched off for the screen");
        line.Screen = null;
        WaitUntil(() => camera.TurnedOnTimes == 3 && line.State.Calls[0].Sending == "camera", "the camera to be switched on for the call");

        // Hung up: off once the moment is over.
        caller.HangUp();
        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
        WaitUntil(
            () =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                line.Tick();
                return camera.TurnedOffTimes == 3;
            },
            "the camera to be switched off after the call");
        Assert.Equal(3, camera.TurnedOnTimes);
    }

    [Fact]
    public async Task A_call_resumed_while_its_camera_is_being_switched_off_gets_one_switched_on_again()
    {
        var clock = new ManualClock();
        var camera = new FakePhoneCamera();
        StreamServer server = Server(camera, clock);
        server.SetSources([TestFrames.Stream("screen1", 1)]);
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;
        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 1, "the call to ring");
        line.Answer();
        Assert.True(await answered, caller.Failure);
        WaitUntil(() => line.State.Calls[0].Sending == "camera", "the camera to be switched on and sent");

        // On hold past the moment; resumed just as the camera is being switched off.
        line.Hold();
        camera.TurningOff = line.Resume;
        clock.Advance(TimeSpan.FromSeconds(3));
        line.Tick();

        WaitUntil(() => camera.TurnedOffTimes == 1, "the camera to be switched off");
        WaitUntil(() => camera.TurnedOnTimes == 2 && line.State.Calls[0].Sending == "camera", "a camera to be switched on again for the call resumed");
        caller.HangUp();
        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
    }

    [Fact]
    public async Task A_camera_on_already_is_sent_and_left_on_and_one_that_cannot_be_switched_on_is_said()
    {
        var clock = new ManualClock();
        var camera = new FakePhoneCamera { Problem = "Webcam cannot be used: another program has it" };
        StreamServer server = Server(camera, clock);
        server.SetSources([TestFrames.Stream("screen1", 1)]);
        using SipEndpoint endpoint = Start(server);
        PhoneLine line = endpoint.Line;

        using var caller = new StandInPhone(_registrar, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Count == 1, "the call to ring");
        line.Answer();
        Assert.True(await answered, caller.Failure);

        // No camera can be switched on: the call goes on without video, and the window is told why, once.
        WaitUntil(() => line.State.CameraProblem == "Webcam cannot be used: another program has it", "the window to be told why there is no video");
        Assert.Null(line.State.Calls[0].Sending);
        Assert.Equal(PhoneCallState.Connected, Assert.Single(line.State.Calls).State);
        server.SetSources([TestFrames.Stream("screen1", 1)]); // the streams change, and the call still wants a camera: not asked again
        Assert.Equal(1, camera.Attempts);

        // Asked again once the call stops wanting one (a screen instead) and wants one again.
        line.Screen = "screen1";
        Assert.Null(line.State.CameraProblem);
        line.Screen = null;
        WaitUntil(() => camera.Attempts == 2 && line.State.CameraProblem is not null, "a camera to be asked for again");

        // A camera switched on by someone else (the viewer page): sent, and the problem forgotten.
        server.SetSources([TestFrames.Stream("screen1", 1), TestFrames.Stream("camera", 3)]);
        WaitUntil(() => line.State.Calls[0].Sending == "camera", "the camera switched on to be sent");
        Assert.Null(line.State.CameraProblem);
        Assert.False(line.State.CameraForCalls);

        // Not the phone's to switch off.
        caller.HangUp();
        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
        clock.Advance(TimeSpan.FromSeconds(10));
        line.Tick();
        Assert.Equal(0, camera.TurnOffCalls);
        Assert.Equal("camera", line.State.Camera);
    }

    /// <summary>A call from <paramref name="from"/> (sound only), answered here.</summary>
    private StandInPhone Answered(PhoneLine line, string from) => Answered(line, from, _microphone);

    /// <summary>As <see cref="Answered(PhoneLine, string)"/>, with the microphone the call is to open.</summary>
    private StandInPhone Answered(PhoneLine line, string from, FakeMicrophone microphone)
    {
        var caller = new StandInPhone(_registrar, video: false, from: from);
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls.Any(call => call.Number == from && call.State == PhoneCallState.Ringing), $"the call from {from} to ring");
        line.Answer();
        Assert.True(answered.Wait(TestTimeouts.Patience) && answered.Result, caller.Failure);
        WaitUntil(() => line.State.Calls.Any(call => call.Number == from && call.State == PhoneCallState.Connected), $"the call from {from} to be answered");
        WaitUntil(() => microphone.IsOpen, "the microphone to open");
        return caller;
    }

    [Fact]
    public void The_microphone_chosen_is_the_calls_and_another_takes_over_during_one_without_a_break()
    {
        FakeMicrophone headset = new(), webcam = new();
        var clock = new ManualClock();
        using SipEndpoint endpoint = Start(Server(headset, webcam, clock: clock));
        PhoneLine line = endpoint.Line;
        Assert.Equal([new PhoneDevice(null, "Windows' default", true), new("headset", "Headset", false), new("webcam", "Webcam microphone", false)], line.Microphones());

        line.ChooseMicrophone("headset");
        Assert.Equal("Headset", line.Microphones().Single(device => device.Chosen).Name);
        Assert.False(headset.IsOpen); // only while a call is answered
        using StandInPhone caller = Answered(line, "400001", headset);
        Assert.False(_microphone.IsOpen);
        for (int i = 0; i < 3; i++)
        {
            headset.Speak(Tone(440));
        }

        caller.NextPacket(SDPMediaTypesEnum.audio);
        caller.NextPacket(SDPMediaTypesEnum.audio);
        RTPPacket last = caller.NextPacket(SDPMediaTypesEnum.audio);

        line.ChooseMicrophone("webcam");
        Assert.True(webcam.IsOpen);
        Assert.False(headset.IsOpen);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        webcam.Speak(Tone(440));
        RTPPacket first = caller.NextPacket(SDPMediaTypesEnum.audio);
        Assert.Equal((ushort)(last.Header.SequenceNumber + 1), first.Header.SequenceNumber);
        Assert.Equal(last.Header.Timestamp + 800, first.Header.Timestamp); // the 100 ms that passed, though the microphone's own clock starts again
        webcam.Speak(Tone(440));
        Assert.Equal(first.Header.Timestamp + 160, caller.NextPacket(SDPMediaTypesEnum.audio).Header.Timestamp);

        line.ChooseMicrophone(null);
        Assert.True(_microphone.IsOpen);
        Assert.False(webcam.IsOpen);
        line.HangUp();
        WaitUntil(() => !_microphone.IsOpen, "the microphone to close");
    }

    [Fact]
    public void A_microphone_that_cannot_be_opened_during_a_call_leaves_it_the_one_it_has_and_says_why()
    {
        FakeMicrophone headset = new(), webcam = new() { Problem = "another program has it to itself" };
        using SipEndpoint endpoint = Start(Server(headset, webcam));
        PhoneLine line = endpoint.Line;
        line.ChooseMicrophone("headset");
        using StandInPhone caller = Answered(line, "400001", headset);

        line.ChooseMicrophone("webcam");
        Assert.Equal("The microphone was not changed: another program has it to itself", line.State.DeviceProblem);
        Assert.Equal("Headset", line.Microphones().Single(device => device.Chosen).Name);
        Assert.True(headset.IsOpen);
        headset.Speak(Tone(440));
        caller.NextPacket(SDPMediaTypesEnum.audio);

        line.ChooseMicrophone("headset"); // what was wrong no longer matters
        Assert.Null(line.State.DeviceProblem);
    }

    [Fact]
    public void A_microphone_chosen_that_cannot_be_opened_for_a_call_leaves_it_the_default_one_and_says_so()
    {
        FakeMicrophone headset = new() { Problem = "it is not connected" }, webcam = new();
        using SipEndpoint endpoint = Start(Server(headset, webcam));
        PhoneLine line = endpoint.Line;
        line.ChooseMicrophone("headset");
        using (StandInPhone caller = Answered(line, "400001"))
        {
            WaitUntil(() => line.State.DeviceProblem == "Windows' default microphone is used: the one chosen would not open (it is not connected)", "the phone to say which microphone it uses");
            Assert.True(line.Microphones().Single(device => device.Id == "headset").Chosen); // for the next call
        }

        WaitUntil(() => line.State.Calls.Count == 0, "the call to end");
        line.ChooseMicrophone("webcam");
        Assert.Null(line.State.DeviceProblem);
    }

    [Fact]
    public async Task With_no_microphone_that_opens_the_window_is_told_and_one_chosen_during_the_call_is_heard()
    {
        FakeMicrophone none = new() { Problem = "there is no recording device" }, webcam = new();
        using SipEndpoint endpoint = Start(_servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, phone: new PhoneDevices(_output, id => (id is null ? none : webcam).Open())));
        PhoneLine line = endpoint.Line;
        using var caller = new StandInPhone(_registrar, video: false, from: "400001");
        Task<bool> answered = caller.CallAsync(token: null);
        WaitUntil(() => line.State.Calls is [{ State: PhoneCallState.Ringing }], "the call to ring");
        line.Answer();
        WaitUntil(() => line.State.DeviceProblem == "The other side hears nothing: the microphone would not open (there is no recording device)", "the phone to say there is no sound");
        Assert.True(await answered, caller.Failure);

        line.ChooseMicrophone("webcam");
        Assert.Null(line.State.DeviceProblem);
        webcam.Speak(Tone(440));
        caller.NextPacket(SDPMediaTypesEnum.audio);
    }

    [Fact]
    public void A_microphone_chosen_and_then_unplugged_is_still_listed_as_the_one_chosen()
    {
        List<(string Id, string Name)> connected = [("headset", "Headset")];
        using SipEndpoint endpoint = Start(Server(new FakeMicrophone(), new FakeMicrophone(), connected));
        endpoint.Line.ChooseMicrophone("headset");
        connected.Clear();
        Assert.Equal([new PhoneDevice(null, "Windows' default", false), new("headset", "Headset (not connected)", true)], endpoint.Line.Microphones());
    }

    [Fact]
    public void A_camera_chosen_during_a_call_that_has_none_is_switched_on_for_it()
    {
        var camera = new FakePhoneCamera { Problem = "Webcam cannot be used: another program has it" };
        using SipEndpoint endpoint = Start(Server(camera, new ManualClock()));
        PhoneLine line = endpoint.Line;
        using StandInPhone caller = Answered(line, "400001");
        WaitUntil(() => line.State.CameraProblem is not null, "the phone to say why there is no video");
        Assert.Equal([new PhoneDevice("cam-1", "Webcam", true), new("cam-2", "Document camera", false)], line.Cameras());

        camera.Problem = null;
        line.ChooseCamera("cam-2");
        Assert.Equal("cam-2", camera.Chosen);
        WaitUntil(() => line.State is { CameraProblem: null, CameraForCalls: true, Calls: [{ Sending: "camera" }] }, "the camera to be sent");
    }

    [Fact]
    public void A_camera_that_cannot_be_changed_to_says_why()
    {
        var camera = new FakePhoneCamera { Refuses = "Document camera cannot be used: another program has it" };
        using SipEndpoint endpoint = Start(Server(camera, new ManualClock()));
        endpoint.Line.ChooseCamera("cam-2");
        Assert.Equal("The camera was not changed: Document camera cannot be used: another program has it", endpoint.Line.State.DeviceProblem);
        camera.Refuses = null;
        endpoint.Line.ChooseCamera("cam-2");
        Assert.Null(endpoint.Line.State.DeviceProblem);
        Assert.Equal(0, camera.Attempts); // no call wants one
    }

    private static SIPRequest WaitForInvite(StandInCallee callee)
    {
        callee.Arrived();
        return callee.Invite!;
    }

    /// <summary>20 ms of a sine tone, as the microphone would give it.</summary>
    private static short[] Tone(double hertz) =>
        [.. Enumerable.Range(0, PcmFormat.SamplesPerFrame).Select(n => (short)(8000 * Math.Sin(2 * Math.PI * hertz * n / PcmFormat.SampleRate)))];

    private StreamServer Server() =>
        _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, phone: new PhoneDevices(_output, _ => _microphone.Open()));

    /// <summary>A server whose phone has two microphones to choose from, beside Windows' default (<see cref="_microphone"/>).</summary>
    private StreamServer Server(FakeMicrophone headset, FakeMicrophone webcam, List<(string Id, string Name)>? connected = null, ManualClock? clock = null) =>
        _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, hasAudio: true, phone: new PhoneDevices(_output, id => (id switch { "headset" => headset, "webcam" => webcam, _ => _microphone }).Open())
        {
            ListMicrophones = () => connected ?? [("headset", "Headset"), ("webcam", "Webcam microphone")],
            Time = clock ?? TimeProvider.System,
        });

    /// <summary>A server whose phone switches a camera on for its calls with <paramref name="camera"/>, waiting the usual moment on <paramref name="clock"/> before switching it off.</summary>
    private StreamServer Server(FakePhoneCamera camera, ManualClock clock)
    {
        StreamServer server = _servers.Create(
            token: Token,
            mode: Capture.Output.VideoMode.H264,
            hasAudio: true,
            phone: new PhoneDevices(_output, _ => _microphone.Open()) { Camera = camera, Time = clock });
        camera.Server = server;
        return server;
    }

    /// <summary>The capture client registered with the stand-in server, which it trusts to decide who may call (--sip-trust), with a password for its challenges.</summary>
    private SipEndpoint Start(StreamServer server, string password = "secret-1")
    {
        var endpoint = new SipEndpoint(new SipAccount("capture", "127.0.0.1", _registrar.Port, SipTransportKind.Tcp, password, TrustsServer: true), server);
        endpoint.Start();
        WaitUntil(() => _registrar.Registered is not null && endpoint.IsRegistered, "the capture client to register");
        return endpoint;
    }
}

/// <summary>
/// The cameras as the phone switches one on for its calls: "camera" among the server's streams
/// while on, as the session publishes a camera switched on; or a problem, when a test says.
/// </summary>
internal sealed class FakePhoneCamera : IPhoneCamera
{
    private int _attempts;
    private int _on;
    private int _off;
    private int _offCalls;
    private volatile bool _turnedOn;
    private Action? _turningOffOnce;

    /// <summary>The server whose streams the camera joins.</summary>
    public StreamServer? Server { get; set; }

    /// <summary>When set, no camera can be switched on, and this is why.</summary>
    public string? Problem { get; set; }

    /// <summary>When set, the camera cannot be changed, and this is why.</summary>
    public string? Refuses { get; set; }

    /// <summary>The camera chosen: the first, until <see cref="Choose"/>.</summary>
    public string Chosen { get; private set; } = "cam-1";

    public IReadOnlyList<PhoneDevice> Cameras => [new("cam-1", "Webcam", Chosen == "cam-1"), new("cam-2", "Document camera", Chosen == "cam-2")];

    public string? Choose(string id)
    {
        if (Refuses is null)
        {
            Chosen = id;
        }

        return Refuses;
    }

    /// <summary>How often the phone asked for a camera.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>How often it switched one on.</summary>
    public int TurnedOnTimes => Volatile.Read(ref _on);

    /// <summary>How often it switched the one it had switched on off.</summary>
    public int TurnedOffTimes => Volatile.Read(ref _off);

    /// <summary>How often the phone asked it to switch off, whether or not it had switched one on.</summary>
    public int TurnOffCalls => Volatile.Read(ref _offCalls);

    /// <summary>Called once as it switches the camera off, before it is: a test can change things meanwhile.</summary>
    public Action? TurningOff { get => _turningOffOnce; set => _turningOffOnce = value; }

    public bool TurnedOn => _turnedOn;

    public string? TurnOn()
    {
        Interlocked.Increment(ref _attempts);
        if (Problem is { } problem)
        {
            return problem;
        }

        StreamServer server = Server!;
        if (server.Sources.Any(source => source.Id.StartsWith("camera", StringComparison.Ordinal)))
        {
            return null;
        }

        _turnedOn = true;
        Interlocked.Increment(ref _on);
        server.SetSources([.. server.Sources, TestFrames.Stream("camera", 3)]);
        return null;
    }

    public void TurnOff()
    {
        Interlocked.Increment(ref _offCalls);
        if (!_turnedOn)
        {
            return;
        }

        Interlocked.Exchange(ref _turningOffOnce, null)?.Invoke();
        _turnedOn = false;
        Interlocked.Increment(ref _off);
        StreamServer server = Server!;
        server.SetSources([.. server.Sources.Where(source => source.Id != "camera")]);
    }
}

/// <summary>A microphone for the phone's calls that says what a test tells it to.</summary>
internal sealed class FakeMicrophone
{
    private readonly object _lock = new();
    private Opened? _open;
    private long _time;

    /// <summary>Whether the phone has it open.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return _open is not null;
            }
        }
    }

    /// <summary>When set, it cannot be opened, and this is why.</summary>
    public string? Problem { get; init; }

    /// <summary>Opens it, as the phone does when a call is answered.</summary>
    public IPhoneMicrophone Open()
    {
        if (Problem is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        lock (_lock)
        {
            _open = new Opened(this);
            return _open;
        }
    }

    /// <summary>Gives 20 ms of sound to the phone, if it has the microphone open.</summary>
    public void Speak(short[] samples)
    {
        Opened? open;
        lock (_lock)
        {
            open = _open;
        }

        open?.Say(new AudioFrame { Samples = samples, Timestamp = Interlocked.Add(ref _time, PcmFormat.FrameDuration) });
    }

    private sealed class Opened(FakeMicrophone microphone) : IPhoneMicrophone
    {
        public event Action<AudioFrame>? Captured;

        public string Name => "Test microphone";

        public void Say(AudioFrame frame) => Captured?.Invoke(frame);

        public void Dispose()
        {
            lock (microphone._lock)
            {
                if (microphone._open == this)
                {
                    microphone._open = null;
                }
            }
        }
    }
}

/// <summary>H.264 of the test frames, made by the software encoder.</summary>
internal static class TestH264
{
    private static readonly ConcurrentDictionary<int, List<EncodedVideoFrame>> Made = new();

    /// <summary>H.264 of the test frames, from the software encoder, a key frame first.</summary>
    public static unsafe List<EncodedVideoFrame> Frames(int count) => Made.GetOrAdd(count, _ =>
    {
        var frames = new List<EncodedVideoFrame>();
        using (H264Encoder encoder = H264Encoders.CreateSoftware(TestFrames.Config))
        using (VideoConverter converter = TestFrames.Nv12Converter())
        {
            encoder.FrameEncoded += frame =>
            {
                lock (frames)
                {
                    frames.Add(frame);
                }
            };
            for (int i = 0; i < count; i++)
            {
                encoder.Encode(TestFrames.CreateNv12(converter, i));
            }
        }

        return frames;
    });
}
