using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MFT;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>
/// The H.264 encoders of this machine: which hardware encoders are installed, and choosing the
/// encoder for a stream.
/// </summary>
internal static unsafe class H264Encoders
{
    public const string SoftwareEncoderName = "Microsoft H264 Encoder MFT";

    private static int s_reportedSoftwareFallback;

    /// <summary>
    /// Creates the best available encoder: each hardware encoder MFT is tried in merit order and
    /// has to pass a short self-test; the Microsoft software encoder is the fallback. With
    /// <see cref="EncoderPreference.Hardware"/> there is no fallback: throws if no hardware encoder works.
    /// </summary>
    public static H264Encoder Create(H264EncoderConfig config, EncoderPreference preference)
    {
        if (preference != EncoderPreference.Software)
        {
            List<(ComPtr<IMFActivate> Activate, string Name)> candidates = EnumerateHardware();
            IMFActivate* chosen = null;
            try
            {
                foreach ((ComPtr<IMFActivate> activate, string name) in candidates)
                {
                    if (TryCreateHardware(activate.Get(), name, config) is { } encoder)
                    {
                        chosen = activate.Get();
                        return encoder;
                    }
                }
            }
            finally
            {
                // The chosen encoder owns its activation object; the other candidates are done with.
                foreach ((ComPtr<IMFActivate> activate, _) in candidates)
                {
                    if (activate.Get() != chosen)
                    {
                        Com.Release(activate.Get());
                    }
                }
            }

            if (preference == EncoderPreference.Hardware)
            {
                throw new InvalidOperationException(candidates.Count == 0
                    ? "No hardware H.264 encoder is installed on this machine."
                    : "None of the hardware H.264 encoders on this machine could be used with these settings.");
            }

            if (Interlocked.Exchange(ref s_reportedSoftwareFallback, 1) == 0)
            {
                Log.Info(candidates.Count == 0
                    ? "No hardware H.264 encoder found; using the software encoder."
                    : "No usable hardware H.264 encoder; falling back to the software encoder.");
            }
        }

        return CreateSoftware(config);
    }

    public static H264Encoder CreateSoftware(H264EncoderConfig config) =>
        new(Mf.CreateTransform(CLSID.CLSID_MSH264EncoderMFT, "software H.264 encoder"), null, SoftwareEncoderName, isHardware: false, config);

    /// <summary>Friendly names of the hardware H.264 encoder MFTs registered on this machine.</summary>
    public static IReadOnlyList<string> ListHardware()
    {
        List<(ComPtr<IMFActivate> Activate, string Name)> candidates = EnumerateHardware();
        foreach ((ComPtr<IMFActivate> activate, _) in candidates)
        {
            Com.Release(activate.Get());
        }

        return candidates.ConvertAll(c => c.Name);
    }

    private static H264Encoder? TryCreateHardware(IMFActivate* activate, string name, H264EncoderConfig config)
    {
        try
        {
            // The self-test runs on a throwaway instance so the live stream starts from a clean encoder.
            // Both use the same activation object; only the encoder that is kept owns (and releases) it.
            using (var probe = new H264Encoder(Activate(activate), activate, name, isHardware: true, config, ownsActivate: false))
            {
                probe.SelfTest();
                probe.Close(drain: false);
            }

            return new H264Encoder(Activate(activate), activate, name, isHardware: true, config, ownsActivate: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Hardware encoder '{name}' cannot be used: {ex.Message}");
            activate->ShutdownObject();
            return null;
        }
    }

    private static IMFTransform* Activate(IMFActivate* activate)
    {
        IMFTransform* transform = null;
        Mf.Check(activate->ActivateObject(__uuidof<IMFTransform>(), (void**)&transform), "Activate encoder MFT");
        return transform;
    }

    private static List<(ComPtr<IMFActivate> Activate, string Name)> EnumerateHardware()
    {
        var outputType = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat.MFVideoFormat_H264 };
        IMFActivate** activates = null;
        uint count = 0;

        HRESULT hr = MFTEnumEx(
            MFT_CATEGORY_VIDEO_ENCODER,
            (uint)(_MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | _MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER),
            null,
            &outputType,
            &activates,
            &count);

        var result = new List<(ComPtr<IMFActivate>, string)>();
        if (hr.FAILED)
        {
            return result;
        }

        int index = 0;
        foreach (ComPtr<IMFActivate> activate in Mf.TakeActivates(activates, count))
        {
            string name = Mf.GetString(activate.Get(), MFT_FRIENDLY_NAME_Attribute) ?? $"Hardware H.264 encoder {index}";
            result.Add((activate, name));
            index++;
        }

        return result;
    }
}
