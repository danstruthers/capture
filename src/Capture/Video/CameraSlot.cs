namespace Capture.Video;

/// <summary>
/// The place of a camera among those captured, from 0, which gives its stream its id and its
/// number. The first is "camera" (100), as it was when only one camera could be captured, so that
/// pages, recordings and scripts made for one camera keep working; the others are "camera2" to
/// "camera4" (103 to 105: 101 and 102 are a region's and a window's).
/// </summary>
/// <param name="Index">From 0, the first camera, to <see cref="MaxCameras"/> - 1.</param>
internal readonly record struct CameraSlot(int Index)
{
    /// <summary>The most cameras captured at once: --camera given that many times, or cameras added by viewers.</summary>
    public const int MaxCameras = 4;

    /// <summary>The first camera's place: the stream "camera".</summary>
    public static CameraSlot First => default;

    /// <summary>Every place there is, in order.</summary>
    public static IEnumerable<CameraSlot> All => Enumerable.Range(0, MaxCameras).Select(index => new CameraSlot(index));

    /// <summary>Every camera stream id there can be, for messages: "camera, camera2, camera3 or camera4".</summary>
    public static string ListIds() => string.Join(", ", All.Take(MaxCameras - 1).Select(slot => slot.StreamId)) + $" or {new CameraSlot(MaxCameras - 1).StreamId}";

    /// <summary>The stream id: "camera" for the first, then "camera2", "camera3" and so on.</summary>
    public string StreamId => Index == 0 ? CameraDevices.StreamId : $"{CameraDevices.StreamId}{Index + 1}";

    /// <summary>The stream's number in binary messages: 100 for the first, then 103, 104 and so on.</summary>
    public int StreamNumber => Index == 0 ? CameraDevices.StreamNumber : CaptureArea.WindowNumber + Index;

    /// <summary>For people, within a sentence: "the camera" for the first, then "camera 2", "camera 3" and so on.</summary>
    public string Label => Index == 0 ? "the camera" : $"camera {Index + 1}";

    /// <summary>As <see cref="Label"/>, to begin a sentence: "The camera", "Camera 2".</summary>
    public string LabelAtStart => char.ToUpperInvariant(Label[0]) + Label[1..];

    /// <summary>The place whose stream has this id; null for an id that is no camera's.</summary>
    public static CameraSlot? FromStreamId(string? id) =>
        All.Where(slot => slot.StreamId == id).Select(slot => (CameraSlot?)slot).FirstOrDefault();

    public override string ToString() => StreamId;
}
