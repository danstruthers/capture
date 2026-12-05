using Capture.Output;
using static Capture.Tests.TestNals;

namespace Capture.Tests;

/// <summary>The parts of the fragmented MP4 writer that need no Media Foundation.</summary>
public sealed class FragmentedMp4WriterTests
{
    [Fact]
    public void An_access_unit_is_stored_as_length_prefixed_NAL_units_without_its_parameter_sets()
    {
        byte[] delimiter = [0x09, 0xF0];
        byte[] annexB =
        [
            .. StartCode, .. delimiter, // access unit delimiter
            .. StartCode, .. Sps,
            0, 0, 1, .. Pps,            // three-byte start code
            .. StartCode, .. Idr,
        ];

        byte[] sample = FragmentedMp4Writer.ToLengthPrefixed(annexB);

        Assert.Equal([0, 0, 0, (byte)Idr.Length, .. Idr], sample);
    }
}
