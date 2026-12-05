using Capture.Video;
using static Capture.Tests.TestNals;

namespace Capture.Tests;

/// <summary>Every key frame has to carry the stream's SPS and PPS, even when the encoder sent them only once.</summary>
public sealed class ParameterSetsTests
{
    [Fact]
    public void A_key_frame_without_parameter_sets_gets_the_ones_seen_before()
    {
        var parameterSets = new ParameterSets();

        Assert.Null(parameterSets.Complete(AccessUnit(Sps, Pps))); // parameter sets alone: nothing to show

        (byte[] data, bool isKeyFrame) = parameterSets.Complete(AccessUnit(Idr))!.Value;
        Assert.True(isKeyFrame);
        Assert.Equal(AccessUnit(Sps, Pps, Idr), data);
        Assert.Equal(AccessUnit(Sps, Pps), parameterSets.SequenceHeader);
    }

    [Fact]
    public void Other_frames_and_complete_key_frames_go_out_as_they_are()
    {
        var parameterSets = new ParameterSets();
        parameterSets.Remember(AccessUnit(Sps, Pps)); // from the encoder's output type

        (byte[] slice, bool sliceIsKey) = parameterSets.Complete(AccessUnit(Slice))!.Value;
        Assert.Equal(AccessUnit(Slice), slice);
        Assert.False(sliceIsKey);

        (byte[] keyFrame, bool keyFrameIsKey) = parameterSets.Complete(AccessUnit(Sps, Pps, Idr))!.Value;
        Assert.Equal(AccessUnit(Sps, Pps, Idr), keyFrame);
        Assert.True(keyFrameIsKey);
    }

    [Fact]
    public void New_parameter_sets_replace_the_old_ones()
    {
        byte[] newSps = [0x67, 0x64, 0x00, 0x28];
        var parameterSets = new ParameterSets();
        parameterSets.Remember(AccessUnit(Sps, Pps));

        parameterSets.Complete(AccessUnit(newSps, Pps, Idr));

        Assert.Equal(AccessUnit(newSps, Pps, Idr), parameterSets.Complete(AccessUnit(Idr))!.Value.Data);
    }
}
