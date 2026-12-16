using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static Capture.Tests.TestTimeouts;

namespace Capture.Tests;

/// <summary>
/// <see cref="SecondaryEncoderSlot{T}"/>: when a stream's live or VP8 encoder is started, let go and
/// replaced, with a stand-in encoder (<see cref="TestEncoder"/>).
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed class SecondaryEncoderSlotTests
{
    private readonly ManualClock _time = new();
    private readonly List<TestEncoder> _made = [];

    [Fact]
    public void One_starts_only_when_a_bit_rate_is_wanted_and_starting_is_allowed()
    {
        var slot = Slot();
        Assert.False(slot.SetTarget(null, mayStart: true));
        Assert.False(slot.SetTarget(500_000, mayStart: false)); // the pipeline has not started
        Assert.Null(slot.Running);
        Assert.Empty(_made);

        Assert.True(slot.SetTarget(500_000, mayStart: true));
        Assert.False(slot.SetTarget(400_000, mayStart: true)); // the one running takes it
        Assert.Same(Assert.Single(_made), slot.Running);
        Assert.False(slot.Failed);

        TestEncoder? taken = slot.Take();
        Assert.Same(_made[0], taken);
        Assert.Null(slot.Running);
        taken!.Dispose();
    }

    [FactNeeding(Needs.MediaFoundation)]
    public void One_that_failed_is_let_go_and_the_stream_gets_no_other()
    {
        var slot = Slot(fails: true);
        Assert.True(slot.SetTarget(500_000, mayStart: true));
        TestEncoder failing = slot.Running!;
        Offer(failing);
        Assert.True(SpinWait.SpinUntil(() => failing.Finished, Patience), "the encoder did not stop when it failed");
        Assert.True(slot.Failed);

        Assert.False(slot.SetTarget(500_000, mayStart: true));
        Assert.Null(slot.Running);
        Assert.True(slot.Failed);
        Assert.Single(_made);
    }

    [Fact]
    public void One_that_stopped_unwanted_is_let_go_and_another_starts_when_wanted_again()
    {
        var slot = Slot();
        Assert.True(slot.SetTarget(500_000, mayStart: true));
        TestEncoder first = slot.Running!;

        Assert.False(slot.SetTarget(null, mayStart: true));
        _time.Advance(SecondaryEncoder.StopDelay);
        Assert.True(SpinWait.SpinUntil(() => first.Finished, Patience), "the encoder did not stop when unwanted");
        Assert.False(slot.Failed);

        Assert.True(slot.SetTarget(500_000, mayStart: true));
        Assert.Equal(2, _made.Count);
        Assert.Same(_made[1], slot.Running);
        slot.Take()!.Dispose();
    }

    private static unsafe void Offer(TestEncoder encoder) => encoder.Offer(Mf.CreateOutputSample(16), 0);

    private SecondaryEncoderSlot<TestEncoder> Slot(bool fails = false) => new(bitrate =>
    {
        var encoder = new TestEncoder(_time, bitrate, fails);
        _made.Add(encoder);
        return encoder;
    });

    /// <summary>Encodes nothing; fails at its first picture if told to.</summary>
    private sealed unsafe class TestEncoder(TimeProvider time, int bitrate, bool fails)
        : SecondaryEncoder("screen1", "test encoder", "test", () => throw new InvalidOperationException("not asked"), time, bitrate, _ => { })
    {
        public override void RequestKeyFrame()
        {
        }

        protected override string FailureMessage(string error) => $"the test encoder failed ({error}).";

        protected override void Encode(IMFSample* picture, long timestamp)
        {
            if (fails)
            {
                throw new InvalidOperationException("as the test asks");
            }
        }

        protected override void DisposeEncoder()
        {
        }
    }
}
