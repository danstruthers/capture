using Capture.Output;

namespace Capture.Tests;

/// <summary>The parts of the fragmented MP4 writer that need no Media Foundation.</summary>
public sealed class FragmentedMp4WriterTests
{
    [Fact]
    public void An_access_unit_is_stored_as_length_prefixed_NAL_units_without_its_parameter_sets()
    {
        byte[] annexB =
        [
            0, 0, 0, 1, 0x09, 0xF0,                   // access unit delimiter
            0, 0, 0, 1, 0x67, 0x42, 0xC0, 0x1E,       // SPS
            0, 0, 1, 0x68, 0xCE, 0x3C, 0x80,          // PPS (three-byte start code)
            0, 0, 0, 1, 0x65, 0x88, 0x84, 0x00, 0x33, // IDR slice
        ];

        byte[] sample = FragmentedMp4Writer.ToLengthPrefixed(annexB);

        Assert.Equal([0, 0, 0, 5, 0x65, 0x88, 0x84, 0x00, 0x33], sample);
    }
}
