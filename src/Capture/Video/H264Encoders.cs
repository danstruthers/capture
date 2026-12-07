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
    /// <summary>The name the software encoder goes by in the log and the state, as Windows names it.</summary>
    public const string SoftwareEncoderName = "Microsoft H264 Encoder MFT";

    private static int s_reportedSoftwareFallback;

    /// <summary>
    /// Creates the best available encoder: each hardware encoder MFT is tried in merit order and
    /// has to pass a short self-test; the Microsoft software encoder is the fallback. With
    /// <see cref="EncoderPreference.Hardware"/> there is no fallback: throws if no hardware encoder works.
    /// </summary>
    public static H264Encoder Create(H264EncoderConfig config, EncoderPreference preference) =>
        Choose(config, preference, EnumerateHardware, CreateSoftware);

    /// <summary>
    /// <see cref="Create"/> with the hardware encoders to try (in order) and the software encoder
    /// given: the first candidate that can be made for <paramref name="config"/> is used. Every
    /// candidate is released afterwards (an encoder holds what it needs of its own). The candidates
    /// are listed only when a hardware encoder may be used.
    /// </summary>
    internal static H264Encoder Choose(
        H264EncoderConfig config,
        EncoderPreference preference,
        Func<IReadOnlyList<IHardwareEncoderCandidate>> listHardware,
        Func<H264EncoderConfig, H264Encoder> createSoftware)
    {
        if (preference == EncoderPreference.Software)
        {
            return createSoftware(config);
        }

        IReadOnlyList<IHardwareEncoderCandidate> candidates = listHardware();
        try
        {
            foreach (IHardwareEncoderCandidate candidate in candidates)
            {
                try
                {
                    return candidate.Create(config);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Hardware encoder '{candidate.Name}' cannot be used: {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (IHardwareEncoderCandidate candidate in candidates)
            {
                candidate.Release();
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

        return createSoftware(config);
    }

    /// <summary>The Microsoft software encoder for <paramref name="config"/>, without a self-test; throws (an <see cref="MfException"/>, as a rule) if it cannot be made or refuses the settings.</summary>
    public static H264Encoder CreateSoftware(H264EncoderConfig config) =>
        new(Mf.CreateTransform(CLSID.CLSID_MSH264EncoderMFT, "software H.264 encoder"), null, SoftwareEncoderName, isHardware: false, config);

    /// <summary>Friendly names of the hardware H.264 encoder MFTs registered on this machine.</summary>
    public static IReadOnlyList<string> ListHardware()
    {
        IReadOnlyList<IHardwareEncoderCandidate> candidates = EnumerateHardware();
        foreach (IHardwareEncoderCandidate candidate in candidates)
        {
            candidate.Release();
        }

        return [.. candidates.Select(candidate => candidate.Name)];
    }

    /// <summary>The hardware H.264 encoder MFTs registered on this machine, best first (merit order).</summary>
    private static IReadOnlyList<IHardwareEncoderCandidate> EnumerateHardware()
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

        var result = new List<IHardwareEncoderCandidate>();
        if (hr.FAILED)
        {
            return result;
        }

        int index = 0;
        foreach (ComPtr<IMFActivate> activate in Mf.TakeActivates(activates, count))
        {
            string name = Mf.GetString(activate.Get(), MFT_FRIENDLY_NAME_Attribute) ?? $"Hardware H.264 encoder {index}";
            result.Add(new MftCandidate(activate, name));
            index++;
        }

        return result;
    }

    /// <summary>A registered hardware encoder MFT, by its activation object, which this holds a reference to until it is released.</summary>
    private sealed class MftCandidate(ComPtr<IMFActivate> activate, string name) : IHardwareEncoderCandidate
    {
        /// <inheritdoc/>
        public string Name { get; } = name;

        /// <inheritdoc/>
        public H264Encoder Create(H264EncoderConfig config)
        {
            IMFActivate* activation = activate.Get();
            try
            {
                // The self-test runs on a throwaway instance so the live stream starts from a clean encoder.
                // Both are made from the same activation object, each holding a reference of its own.
                // The test's pictures are in memory, so the throwaway one is not offered the GPU path's device.
                using (var probe = new H264Encoder(Activate(activation), activation, Name, isHardware: true, config with { Surfaces = null }))
                {
                    probe.SelfTest();
                    probe.Close(drain: false);
                }

                return new H264Encoder(Activate(activation), activation, Name, isHardware: true, config);
            }
            catch
            {
                activation->ShutdownObject();
                throw;
            }
        }

        /// <inheritdoc/>
        public void Release() => Com.Release(activate.Get());

        private static IMFTransform* Activate(IMFActivate* activate)
        {
            IMFTransform* transform = null;
            Mf.Check(activate->ActivateObject(__uuidof<IMFTransform>(), (void**)&transform), "Activate encoder MFT");
            return transform;
        }
    }
}

/// <summary>A hardware encoder that <see cref="H264Encoders.Choose"/> can try.</summary>
internal interface IHardwareEncoderCandidate
{
    /// <summary>Its friendly name, for the log and the state.</summary>
    string Name { get; }

    /// <summary>An encoder for these settings, once it has passed a short self-test; throws if it cannot be used. The encoder holds references of its own to what it was made from.</summary>
    H264Encoder Create(H264EncoderConfig config);

    /// <summary>Lets go of the candidate, whether an encoder was made from it or not.</summary>
    void Release();
}
