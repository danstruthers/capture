using System.Net;
using Capture.Output;
using Capture.Phone;
using SIPSorcery.Net;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// What a call's media session does beside SIPSorcery's own. An offer whose sound and video go by the
/// same number (<see cref="SipMedia.KeepApart"/>), which SDP allows as each has its own port, but
/// which SIPSorcery takes all for sound; and holding and resuming a call while an answer comes.
/// </summary>
public sealed class SipMediaTests
{
    [Fact]
    public void Sound_gives_up_the_number_it_shares_with_video_when_it_has_another()
    {
        SDP offer = Offer("102 9 0 103", "102 108", "a=rtpmap:102 opus/48000/2", "a=rtpmap:103 telephone-event/48000");
        SipMedia.KeepApart(offer);
        Assert.Equal("9 0 103 | 102 108", Numbers(offer));
    }

    [Fact]
    public void Telephone_events_give_up_a_shared_number_and_are_no_reason_to_drop_the_only_codec()
    {
        SDP offer = Offer("102 103", "102 103 108", "a=rtpmap:102 opus/48000/2", "a=rtpmap:103 telephone-event/48000");
        SipMedia.KeepApart(offer);
        Assert.Equal("102 | 103 108", Numbers(offer));
    }

    [Fact]
    public void Video_that_has_no_other_number_is_turned_down_rather_than_the_only_sound()
    {
        SDP offer = Offer("96", "96", "a=rtpmap:96 opus/48000/2");
        SipMedia.KeepApart(offer);
        Assert.Equal([96], offer.Media[0].MediaFormats.Keys);
        Assert.Equal(0, offer.Media[1].Port);
    }

    [Fact]
    public void An_offer_whose_numbers_differ_is_left_as_it_is()
    {
        SDP offer = Offer("111 9 101", "96 97", "a=rtpmap:111 opus/48000/2", "a=rtpmap:101 telephone-event/8000");
        SipMedia.KeepApart(offer);
        Assert.Equal("111 9 101 | 96 97", Numbers(offer));
    }

    [Fact]
    public void Sound_alone_is_left_as_it_is()
    {
        SDP offer = SDP.ParseSDPDescription("v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 5000 RTP/AVP 0 8\r\n");
        SipMedia.KeepApart(offer);
        Assert.Equal([0, 8], offer.Media[0].MediaFormats.Keys);
    }

    /// <summary>
    /// SIPSorcery works out each medium's direction from what the far end said and then sets it. A
    /// change asked for in between (Resume, just as the answer to Hold comes) would be lost, and the
    /// next offer would hold the call again.
    /// </summary>
    [Fact]
    public async Task A_direction_asked_for_while_an_answer_is_being_applied_waits_until_it_has_been()
    {
        using RTPSession near = SipMedia.Session(encrypted: false);
        using RTPSession far = Media(encrypted: false, IPAddress.Loopback);
        foreach (RTPSession session in new[] { near, far })
        {
            session.addTrack(new MediaStreamTrack(PhoneCall.AudioFormats(), MediaStreamStatusEnum.SendRecv));
        }

        near.SetMediaStreamStatus(SDPMediaTypesEnum.audio, MediaStreamStatusEnum.SendOnly);
        SDP offer = near.CreateOffer(IPAddress.Loopback);
        Assert.Equal(SetDescriptionResultEnum.OK, near.SetLocalDescription(SdpType.offer, offer));
        Assert.Equal(SetDescriptionResultEnum.OK, far.SetRemoteDescription(SdpType.offer, offer));
        SDP answer = far.CreateAnswer(IPAddress.Loopback);

        Task? change = null;
        bool waited = false;
        near.OnRemoteDescriptionChanged += _ =>
        {
            // As the user agent asks for it: through the interface.
            change = Task.Factory.StartNew(
                () => ((IMediaSession)near).SetMediaStreamStatus(SDPMediaTypesEnum.audio, MediaStreamStatusEnum.SendRecv),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            waited = !change.Wait(TimeSpan.FromMilliseconds(300));
        };
        Assert.Equal(SetDescriptionResultEnum.OK, near.SetRemoteDescription(SdpType.answer, answer));
        Assert.True(waited, "The direction was changed while the answer was being applied.");

        await change!.WaitAsync(TestTimeouts.Patience);
        Assert.Equal(MediaStreamStatusEnum.SendRecv, Assert.Single(near.CreateOffer(IPAddress.Loopback).Media).MediaStreamStatus);
        near.Close("test over");
        far.Close("test over");
    }

    private static string Numbers(SDP sdp) => string.Join(" | ", sdp.Media.Select(media => string.Join(' ', media.MediaFormats.Keys)));

    private static SDP Offer(string sound, string video, params string[] soundMaps)
    {
        string[] lines =
        [
            "v=0", "o=- 1 1 IN IP4 127.0.0.1", "s=-", "c=IN IP4 127.0.0.1", "t=0 0",
            $"m=audio 5000 RTP/AVP {sound}", .. soundMaps,
            $"m=video 5002 RTP/AVP {video}", .. video.Split(' ').Select(number => $"a=rtpmap:{number} H264/90000"),
        ];
        return SDP.ParseSDPDescription(string.Join("\r\n", lines) + "\r\n");
    }
}
