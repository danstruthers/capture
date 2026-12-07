namespace Capture.Video;

/// <summary>Whether a screen stream's pictures go from desktop duplication to the H.264 encoder without leaving the GPU (--gpu-path).</summary>
internal enum GpuPath
{
    /// <summary>
    /// While the stream's encoder is a hardware one that takes Direct3D 11 surfaces from the device
    /// its screens are duplicated on; never on a PC that has no hardware encoder, nor with --encoder software.
    /// </summary>
    Auto,

    /// <summary>
    /// Whenever the stream's screens are duplicated on one device, the software encoder included,
    /// which is handed the surfaces as they are (Media Foundation reads each back for it).
    /// </summary>
    On,

    /// <summary>Never: every picture is read back and converted on the CPU, as without the option.</summary>
    Off,
}

/// <summary>
/// The rules of the GPU path, in one place: what --gpu-path means for a session, and whether one
/// picture takes the GPU path or the CPU path. The overriding rule is privacy: a picture goes the
/// GPU path only when everything <see cref="StreamPrivacy"/> paints on it (<see cref="PrivacyPaint"/>)
/// is painted on the GPU too; anything that is not sends that picture down the CPU path.
/// </summary>
internal static class GpuPathRules
{
    /// <summary>
    /// For each kind of <see cref="PrivacyPaint"/>, whether the GPU path paints it
    /// (<see cref="GpuPrivacyPainter"/>). Every kind has to be here (a test checks); a kind that is
    /// not counts as not painted on the GPU, so its pictures go the CPU path.
    /// </summary>
    public static IReadOnlyDictionary<PrivacyPaint, bool> PaintedOnGpu { get; } = new Dictionary<PrivacyPaint, bool>
    {
        // Made on the CPU from the last picture; while it shows, the source is not even read.
        [PrivacyPaint.Card] = false,

        // Copied over the picture from the pixels drawn once for each box: byte for byte the CPU's.
        [PrivacyPaint.BlankBoxes] = true,

        // Worked out from the picture under it, on the CPU (RedactionBlur).
        [PrivacyPaint.BlurredBoxes] = false,

        // Copied over the picture from the camera picture scaled once for the stream: byte for byte the CPU's.
        [PrivacyPaint.Inset] = true,
    };

    /// <summary>
    /// What --gpu-path <paramref name="asked"/> means for a session: auto is off where no hardware
    /// encoder can be used at all (--encoder software, or none installed), so that the screens are
    /// captured exactly as without the GPU path.
    /// </summary>
    public static GpuPath ForSession(GpuPath asked, EncoderPreference encoder, bool hardwareEncoderInstalled) =>
        asked == GpuPath.Auto && (encoder == EncoderPreference.Software || !hardwareEncoderInstalled) ? GpuPath.Off : asked;

    /// <summary>Whether every kind of paint in <paramref name="needs"/> is painted on the GPU.</summary>
    public static bool AllPaintedOnGpu(PrivacyPaint needs)
    {
        for (int bit = 1; bit != 0; bit <<= 1)
        {
            if (((int)needs & bit) != 0 && !(PaintedOnGpu.TryGetValue((PrivacyPaint)bit, out bool painted) && painted))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a picture goes to the H.264 encoder on the GPU path: --gpu-path allows it
    /// (<paramref name="mode"/>; for auto only while <paramref name="encoderTakesSurfaces"/>), the
    /// stream's GPU path has not failed, the source put the picture together on the GPU
    /// (<paramref name="pictureOnGpu"/>), and everything the picture needs painted
    /// (<paramref name="needs"/>) is painted on the GPU. Otherwise it goes the CPU path.
    /// </summary>
    public static bool TakesGpuPath(GpuPath mode, bool encoderTakesSurfaces, bool failed, bool pictureOnGpu, PrivacyPaint needs) =>
        WantsPictures(mode, encoderTakesSurfaces, failed) && pictureOnGpu && AllPaintedOnGpu(needs);

    /// <summary>
    /// Whether the stream wants its source to put pictures together on the GPU at all: --gpu-path
    /// allows it (for auto, while the encoder takes surfaces) and its GPU path has not failed.
    /// </summary>
    public static bool WantsPictures(GpuPath mode, bool encoderTakesSurfaces, bool failed) =>
        !failed && (mode == GpuPath.On || (mode == GpuPath.Auto && encoderTakesSurfaces));
}
