namespace Capture.Tests;

/// <summary>Made-up H.264 NAL units, short but each with the right type in its header, and access units made of them.</summary>
internal static class TestNals
{
    /// <summary>The four-byte Annex B start code.</summary>
    public static readonly byte[] StartCode = [0, 0, 0, 1];

    /// <summary>A sequence parameter set (type 7): Baseline profile, level 3.1.</summary>
    public static readonly byte[] Sps = [0x67, 0x42, 0xC0, 0x1F];

    /// <summary>A picture parameter set (type 8).</summary>
    public static readonly byte[] Pps = [0x68, 0xCE, 0x3C, 0x80];

    /// <summary>The slice of a key frame (type 5, IDR).</summary>
    public static readonly byte[] Idr = [0x65, 0x88, 0x84, 0x21];

    /// <summary>The slice of any other frame (type 1).</summary>
    public static readonly byte[] Slice = [0x41, 0x9A, 0x02, 0x10];

    /// <summary>An access unit in Annex B form: each NAL unit behind a four-byte start code.</summary>
    public static byte[] AccessUnit(params byte[][] nals) => [.. nals.SelectMany(nal => StartCode.Concat(nal))];
}
