using System.Runtime.InteropServices;
using Capture.Audio;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Tests;

/// <summary>What a test needs from the machine it runs on, beyond Windows.</summary>
[Flags]
public enum Needs
{
    /// <summary>An interactive desktop with at least one screen.</summary>
    Screen = 1,

    /// <summary>At least two screens.</summary>
    TwoScreens = 2,

    /// <summary>Screens that leave part of the desktop rectangle uncovered (screens of different sizes or offsets).</summary>
    DesktopWithGaps = 4,

    /// <summary>DXGI desktop duplication of the primary screen (not in services and some remote sessions).</summary>
    DesktopDuplication = 8,

    /// <summary>At least one audio device, recording or playback.</summary>
    AudioDevices = 16,

    /// <summary>A camera.</summary>
    Camera = 32,

    /// <summary>Media Foundation with its H.264 encoder (not on Windows Server without the Media Foundation feature, nor on N editions without the Media Feature Pack).</summary>
    MediaFoundation = 64,

    /// <summary>A hardware H.264 encoder (a GPU's), which many PCs have and some do not.</summary>
    HardwareEncoder = 128,

    /// <summary>An S3 bucket to test against, named in CAPTURE_TEST_S3 (s3://bucket/prefix), with the AWS SDK's own credentials.</summary>
    S3 = 256,

    /// <summary>An Azure Blob Storage container to test against, named in CAPTURE_TEST_AZURE, with a SAS in CAPTURE_TEST_AZURE_SAS (or DefaultAzureCredential).</summary>
    AzureBlobStorage = 512,

    /// <summary>A Google Cloud Storage bucket to test against, named in CAPTURE_TEST_GCS (gs://bucket/prefix), with Application Default Credentials.</summary>
    GoogleCloudStorage = 1024,

    /// <summary>A Direct3D 11 video processor that converts BGRA to NV12 on the default graphics adapter: a GPU's (WARP, and a runner's basic display adapter, have none), for the GPU path (--gpu-path).</summary>
    VideoProcessor = 2048,

    /// <summary>A SIP server to test against, with two accounts on it that may call each other, named in CAPTURE_TEST_SIP and CAPTURE_TEST_SIP_OTHER (<see cref="SipServerTests"/>).</summary>
    SipServer = 4096,
}

/// <summary>A test that is skipped, saying why, on a machine without what it <see cref="Needs"/>.</summary>
public sealed class FactNeedingAttribute : FactAttribute
{
    public FactNeedingAttribute(Needs needs) => Skip = Machine.Lacks(needs);
}

/// <summary>A theory that is skipped, saying why, on a machine without what it <see cref="Needs"/>.</summary>
public sealed class TheoryNeedingAttribute : TheoryAttribute
{
    public TheoryNeedingAttribute(Needs needs) => Skip = Machine.Lacks(needs);
}

/// <summary>What this machine has, found out once per test run.</summary>
internal static unsafe class Machine
{
    private static readonly Lazy<IReadOnlyList<DisplayInfo>> s_displays = new(() =>
    {
        Win32.EnableDpiAwareness();
        try
        {
            return DisplayInfo.Enumerate();
        }
        catch (Exception)
        {
            return [];
        }
    });

    private static readonly Lazy<bool> s_duplication = new(() =>
    {
        if (s_displays.Value.FirstOrDefault(display => display.IsPrimary) is not { } primary)
        {
            return false;
        }

        try
        {
            using var capturer = new ScreenCapturer(CaptureArea.ForScreen(primary), drawCursor: false, CaptureMethod.Dxgi);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    });

    private static readonly Lazy<bool> s_audioDevices = new(() =>
    {
        try
        {
            return AudioDevices.Enumerate().Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    });

    private static readonly Lazy<bool> s_mediaFoundation = new(() =>
    {
        try
        {
            Mf.Startup();
            try
            {
                Com.Release(Mf.CreateTransform(CLSID.CLSID_MSH264EncoderMFT, "software H.264 encoder"));
                return true;
            }
            finally
            {
                Mf.Shutdown();
            }
        }
        catch (Exception)
        {
            return false;
        }
    });

    private static readonly Lazy<IReadOnlyList<CameraDevice>> s_cameras = new(() =>
    {
        try
        {
            Mf.Startup();
            try
            {
                return CameraDevices.Enumerate();
            }
            finally
            {
                Mf.Shutdown();
            }
        }
        catch (Exception)
        {
            return [];
        }
    });

    public static IReadOnlyList<DisplayInfo> Displays => s_displays.Value;

    public static IReadOnlyList<CameraDevice> Cameras => s_cameras.Value;

    public static IReadOnlyList<string> HardwareEncoders => s_hardwareEncoders.Value;

    private static readonly Lazy<IReadOnlyList<string>> s_hardwareEncoders = new(() =>
    {
        try
        {
            Mf.Startup();
            try
            {
                return H264Encoders.ListHardware();
            }
            finally
            {
                Mf.Shutdown();
            }
        }
        catch (Exception)
        {
            return [];
        }
    });

    public static bool HasMediaFoundation => s_mediaFoundation.Value;

    private static readonly Lazy<bool> s_videoProcessor = new(() =>
    {
        try
        {
            using GpuDevice? device = GpuDevice.TryCreate(null, out _);
            if (device is not { HasVideo: true })
            {
                return false;
            }

            using var converter = new GpuNv12Converter(device, 64, 64, 64, 64, bt709: false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    });

    /// <summary>
    /// What this machine must have, from CAPTURE_TEST_REQUIRE (names of <see cref="Needs"/>, separated
    /// by commas: "Camera,DesktopDuplication,TwoScreens"). On a machine that is meant to have them, a
    /// test that needs one is never skipped: if the thing is missing, or the product cannot find it
    /// any more, the test runs and fails rather than passing quietly as skipped.
    /// </summary>
    public static Needs Required { get; } = ReadRequired(out s_unknownRequirements);

    /// <summary>Names in CAPTURE_TEST_REQUIRE that are not <see cref="Needs"/>; a test reports them.</summary>
    public static IReadOnlyList<string> UnknownRequirements => s_unknownRequirements;

    private static readonly IReadOnlyList<string> s_unknownRequirements;

    /// <summary>Why a test that needs <paramref name="needs"/> is skipped on this machine, or null if it runs.</summary>
    public static string? Lacks(Needs needs) => Missing(needs & ~Required);

    /// <summary>Why this machine cannot do what <paramref name="needs"/> says, or null if it can; whatever is required.</summary>
    public static string? Missing(Needs needs)
    {
        if (needs.HasFlag(Needs.Screen) && Displays.Count == 0)
        {
            return "needs a screen (an interactive desktop)";
        }

        if (needs.HasFlag(Needs.TwoScreens) && Displays.Count < 2)
        {
            return "needs two screens";
        }

        if (needs.HasFlag(Needs.DesktopWithGaps) && (Displays.Count == 0 || !HasGaps(CaptureArea.ForDesktop(Displays))))
        {
            return "needs screens that leave part of the desktop uncovered";
        }

        if (needs.HasFlag(Needs.DesktopDuplication) && !s_duplication.Value)
        {
            return "needs DXGI desktop duplication, which this session does not have";
        }

        if (needs.HasFlag(Needs.AudioDevices) && !s_audioDevices.Value)
        {
            return "needs an audio device";
        }

        if (needs.HasFlag(Needs.MediaFoundation) && !HasMediaFoundation)
        {
            return "needs Media Foundation and its H.264 encoder";
        }

        if (needs.HasFlag(Needs.Camera) && Cameras.Count == 0)
        {
            return "needs a camera";
        }

        if (needs.HasFlag(Needs.HardwareEncoder) && HardwareEncoders.Count == 0)
        {
            return "needs a hardware H.264 encoder";
        }

        if (needs.HasFlag(Needs.VideoProcessor) && !s_videoProcessor.Value)
        {
            return "needs a Direct3D 11 video processor (a GPU's) on the default graphics adapter";
        }

        if (needs.HasFlag(Needs.SipServer) && (Environment.GetEnvironmentVariable("CAPTURE_TEST_SIP") is not { Length: > 0 } || Environment.GetEnvironmentVariable("CAPTURE_TEST_SIP_OTHER") is not { Length: > 0 }))
        {
            return "needs CAPTURE_TEST_SIP and CAPTURE_TEST_SIP_OTHER: two accounts on a SIP server to test against (see docs/development.md)";
        }

        foreach ((Needs need, string variable) in new[] { (Needs.S3, "CAPTURE_TEST_S3"), (Needs.AzureBlobStorage, "CAPTURE_TEST_AZURE"), (Needs.GoogleCloudStorage, "CAPTURE_TEST_GCS") })
        {
            if (needs.HasFlag(need) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            {
                return $"needs {variable}: the address of cloud storage to test against (see docs/development.md)";
            }
        }

        return null;
    }

    private static Needs ReadRequired(out IReadOnlyList<string> unknown)
    {
        var required = (Needs)0;
        var notNeeds = new List<string>();
        foreach (string name in (Environment.GetEnvironmentVariable("CAPTURE_TEST_REQUIRE") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse(name, ignoreCase: true, out Needs need) && Enum.IsDefined(need))
            {
                required |= need;
            }
            else
            {
                notNeeds.Add(name);
            }
        }

        unknown = notNeeds;
        return required;
    }

    /// <summary>A point of the desktop rectangle that no screen covers, if there is one.</summary>
    public static (int X, int Y)? FindUncoveredPixel(CaptureArea area)
    {
        for (int y = 0; y < area.Height; y += 16)
        {
            for (int x = 0; x < area.Width; x += 16)
            {
                int desktopX = area.Left + x;
                int desktopY = area.Top + y;
                if (!area.Displays.Any(d => desktopX >= d.Left && desktopX < d.Right && desktopY >= d.Top && desktopY < d.Bottom))
                {
                    return (x, y);
                }
            }
        }

        return null;
    }

    private static bool HasGaps(CaptureArea area) => FindUncoveredPixel(area) is not null;
}
