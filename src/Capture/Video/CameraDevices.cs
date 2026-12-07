using System.Text;
using System.Text.RegularExpressions;
using Capture.Interop;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Video;

/// <summary>A camera connected to this machine.</summary>
/// <param name="Id">Windows' symbolic link for the device: stable while it stays plugged into the same port.</param>
/// <param name="Name">Its name, as Windows shows it.</param>
/// <param name="Number">Its place in the list, from 1, for --camera and --list-devices.</param>
internal sealed record CameraDevice(string Id, string Name, int Number);

/// <summary>One way a camera can deliver pictures: a format, a size and a frame rate.</summary>
/// <param name="Subtype">The Media Foundation video subtype the camera sends: NV12, YUY2, MJPG and so on.</param>
/// <param name="Width">The picture's width in pixels.</param>
/// <param name="Height">The picture's height in pixels.</param>
/// <param name="Fps">Frames a second, to two decimals: 29.97, 30.</param>
internal sealed record CameraMode(Guid Subtype, int Width, int Height, double Fps)
{
    /// <summary>"NV12", "MJPG", "YUY2".</summary>
    public string Format => CameraDevices.FourCc(Subtype);

    public override string ToString() => $"{Format} {Width}x{Height} at {Fps:0.##} fps";
}

/// <summary>Finding cameras, and choosing how to run one.</summary>
internal static unsafe partial class CameraDevices
{
    /// <summary>The stream id of the first camera, in the state and in every request; the others' follow from it (<see cref="CameraSlot.StreamId"/>).</summary>
    public const string StreamId = "camera";

    /// <summary>Identifies the first camera's pictures in binary messages; screens are 1 to 64, the desktop 0, the other cameras 103 to 105 (<see cref="CameraSlot.StreamNumber"/>).</summary>
    public const int StreamNumber = 100;

    /// <summary>Formats in the order they are preferred, when a camera offers the same size and rate in several: uncompressed needs no decoding.</summary>
    private static readonly Guid[] PreferredFormats = [MFVideoFormat.MFVideoFormat_NV12, MFVideoFormat.MFVideoFormat_YUY2, MFVideoFormat.MFVideoFormat_MJPG];

    /// <summary>The cameras connected now, in Windows' order.</summary>
    public static IReadOnlyList<CameraDevice> Enumerate()
    {
        IMFAttributes* attributes = Mf.CreateAttributes(1);
        try
        {
            Mf.Set(attributes, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
            IMFActivate** activates = null;
            uint count = 0;
            Mf.Check(MFEnumDeviceSources(attributes, &activates, &count), "MFEnumDeviceSources");

            var cameras = new List<CameraDevice>((int)count);
            foreach (ComPtr<IMFActivate> owned in Mf.TakeActivates(activates, count))
            {
                IMFActivate* activate = owned.Get();
                string? id = Mf.GetString(activate, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
                string? name = Mf.GetString(activate, MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);
                if (id is not null)
                {
                    cameras.Add(new CameraDevice(id, DeviceLookup.Tidy(name ?? "Camera"), cameras.Count + 1));
                }

                Com.Release(activate);
            }

            return cameras;
        }
        finally
        {
            Com.Release(attributes);
        }
    }

    /// <summary>
    /// The camera an option names: its number in --list-devices, its id, or (part of) its name.
    /// Throws <see cref="ArgumentException"/>, saying what is wrong, if that is not exactly one camera.
    /// </summary>
    public static CameraDevice Find(string selector) => Find(Enumerate(), selector);

    /// <summary>As <see cref="Find(string)"/>, but among <paramref name="cameras"/>, not the cameras connected now.</summary>
    internal static CameraDevice Find(IReadOnlyList<CameraDevice> cameras, string selector)
    {
        if (DeviceLookup.IsNumber(selector, out int number))
        {
            return cameras.FirstOrDefault(camera => camera.Number == number)
                ?? throw new ArgumentException(cameras.Count == 0 ? "There is no camera." : $"Camera {number} does not exist.");
        }

        return DeviceLookup.ByIdOrName(cameras, selector, camera => camera.Id, camera => camera.Name, "cameras", "the camera number")
            ?? throw new ArgumentException($"No camera has a name containing \"{DeviceLookup.Tidy(selector)}\".");
    }

    /// <summary>
    /// The cameras the options name (--camera, given once for each), in order; the cameras
    /// connected are only looked at when some are named. Throws <see cref="ArgumentException"/>,
    /// saying what is wrong, if one is not exactly one camera, or two name the same camera.
    /// </summary>
    public static CameraDevice[] FindAll(IReadOnlyList<string> selectors) => selectors.Count == 0 ? [] : FindAll(Enumerate(), selectors);

    /// <summary>As <see cref="FindAll(IReadOnlyList{string})"/>, but among <paramref name="cameras"/>, not the cameras connected now.</summary>
    internal static CameraDevice[] FindAll(IReadOnlyList<CameraDevice> cameras, IReadOnlyList<string> selectors)
    {
        var found = new List<CameraDevice>();
        foreach (string selector in selectors)
        {
            CameraDevice camera = Find(cameras, selector);
            if (found.Contains(camera))
            {
                throw new ArgumentException($"--camera names {camera.Name} twice (as \"{DeviceLookup.Tidy(selector)}\" too): a camera is captured once at most.");
            }

            found.Add(camera);
        }

        return [.. found];
    }

    /// <summary>
    /// The mode to run a camera in for <paramref name="fps"/> frames a second, when its video may be
    /// at most <paramref name="maxWidth"/> by <paramref name="maxHeight"/>: among the modes that
    /// deliver at least that rate (or, when none does, the fastest rate there is), the one giving the
    /// largest video once scaled to fit, and of those the smallest picture, as a larger one would only
    /// be scaled down at a cost. Ties go to the preferred format, then to the lowest rate that will do
    /// (29.97 before 30).
    /// </summary>
    internal static CameraMode? ChooseMode(IReadOnlyList<CameraMode> modes, int fps, int maxWidth = int.MaxValue, int maxHeight = int.MaxValue)
    {
        if (modes.Count == 0)
        {
            return null;
        }

        double target = Math.Min(fps, modes.Max(mode => mode.Fps));
        return modes
            .Where(mode => Delivers(mode.Fps, target))
            .OrderByDescending(mode => VideoArea(mode, maxWidth, maxHeight))
            .ThenBy(mode => (long)mode.Width * mode.Height)
            .ThenBy(mode => FormatRank(mode.Subtype))
            .ThenBy(mode => mode.Fps)
            .First();
    }

    /// <summary>
    /// The modes, for --list-devices: one line per picture size, largest first, with each format's
    /// fastest rate at that size, fastest first ("1920x1080: MJPG 30 fps, YUY2 5 fps").
    /// </summary>
    internal static IEnumerable<string> DescribeModes(IReadOnlyList<CameraMode> modes) =>
        modes.GroupBy(mode => (mode.Width, mode.Height))
            .OrderByDescending(size => (long)size.Key.Width * size.Key.Height)
            .ThenByDescending(size => size.Key.Width)
            .Select(size => $"{size.Key.Width}x{size.Key.Height}: " + string.Join(", ", size
                .GroupBy(mode => mode.Subtype)
                .Select(format => (Name: FourCc(format.Key), Fps: format.Max(mode => mode.Fps), Rank: FormatRank(format.Key)))
                .OrderByDescending(format => format.Fps)
                .ThenBy(format => format.Rank)
                .Select(format => $"{format.Name} {format.Fps:0.##} fps")));

    /// <summary>Whether a camera running at <paramref name="modeFps"/> delivers <paramref name="fps"/> frames a second: 29.97 counts as 30.</summary>
    public static bool Delivers(double modeFps, double fps) => modeFps >= fps - 0.1;

    /// <summary>The size of the video a mode gives: its picture, scaled down (keeping its shape) to fit the maximum.</summary>
    private static long VideoArea(CameraMode mode, int maxWidth, int maxHeight)
    {
        double scale = VideoSize.FitScale(mode.Width, mode.Height, maxWidth, maxHeight);
        return (long)VideoSize.Even(mode.Width * scale) * VideoSize.Even(mode.Height * scale);
    }

    /// <summary>A media subtype's four-character code: "NV12" for MFVideoFormat_NV12.</summary>
    internal static string FourCc(Guid subtype)
    {
        byte[] bytes = subtype.ToByteArray();
        string code = Encoding.ASCII.GetString(bytes, 0, 4);
        return code.All(c => c is >= ' ' and <= '~') ? code.TrimEnd() : subtype.ToString();
    }

    private static int FormatRank(Guid subtype)
    {
        int rank = Array.IndexOf(PreferredFormats, subtype);
        return rank < 0 ? PreferredFormats.Length : rank;
    }
}
