using System.Reflection;
using Capture.Interop;
using Capture.Video;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>
/// The GPU path's rules (<see cref="GpuPathRules"/>): what --gpu-path means for a session, and that
/// a picture takes the GPU path only when everything <see cref="StreamPrivacy"/> paints on it is
/// painted on the GPU too. Several tests here fail when StreamPrivacy gains a way of changing a
/// picture that the rules do not know about.
/// </summary>
[Collection(MediaFoundationCollection.Name)]
public sealed unsafe class GpuPathRulesTests
{
    private static readonly DisplayInfo Screen1 = new(0, @"\.\DISPLAY1", 0, 0, TestFrames.Width, TestFrames.Height, true);

    private readonly MediaClock _clock = new();

    [Fact]
    public void Every_kind_of_privacy_paint_is_decided_for_the_GPU_path()
    {
        PrivacyPaint[] kinds = [.. Enum.GetValues<PrivacyPaint>().Where(kind => kind != PrivacyPaint.None)];

        // One bit each, so that what a picture needs can be told apart kind by kind.
        Assert.All(kinds, kind => Assert.True(int.IsPow2((int)kind), $"{kind} is not a single kind"));

        // Every kind is decided, and nothing else is.
        Assert.Equal(kinds.Order(), GpuPathRules.PaintedOnGpu.Keys.Order());

        // As decided: what is copied from pixels the CPU drew once is painted on the GPU; the rest is not.
        Assert.Equal(
            [PrivacyPaint.BlankBoxes, PrivacyPaint.Inset],
            GpuPathRules.PaintedOnGpu.Where(entry => entry.Value).Select(entry => entry.Key).Order());
    }

    [Fact]
    public void Every_redaction_look_is_a_kind_of_privacy_paint()
    {
        foreach (RedactionVideo look in Enum.GetValues<RedactionVideo>())
        {
            PrivacyPaint paint = RedactionMask.PaintOf(look);
            Assert.True(GpuPathRules.PaintedOnGpu.ContainsKey(paint), $"{look} paints {paint}, which the GPU path's rules do not decide");
        }
    }

    [Fact]
    public void StreamPrivacy_has_no_part_the_GPU_paths_rules_do_not_know_about()
    {
        // What StreamPrivacy holds, by type. A new part (a new overlay, say) fails this test: say what
        // it paints in PrivacyPaint, have PaintFor report it, decide it in GpuPathRules.PaintedOnGpu
        // (and paint it in GpuPrivacyPainter if the GPU is to paint it), then add it here.
        Type[] known =
        [
            typeof(IFrameSource), typeof(IScreenSource), typeof(PauseTimeline), typeof(Privacy), typeof(RedactionMask),
            typeof(PauseCard), typeof(InsetPainter), typeof(CameraInset), typeof(Action<IntPtr>), typeof(byte*), typeof(long),
        ];
        Type[] parts = [.. typeof(StreamPrivacy).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Select(field => field.FieldType)];

        Assert.All(parts, part => Assert.Contains(part, known));
    }

    [Fact]
    public void A_picture_takes_the_GPU_path_only_when_everything_it_needs_is_painted_there()
    {
        // Every mode, encoder, failure, source and combination of paint: written out on its own here.
        foreach (GpuPath mode in Enum.GetValues<GpuPath>())
        {
            foreach (bool takesSurfaces in new[] { false, true })
            {
                foreach (bool failed in new[] { false, true })
                {
                    foreach (bool onGpu in new[] { false, true })
                    {
                        for (int needs = 0; needs < 16; needs++)
                        {
                            var paint = (PrivacyPaint)needs;
                            bool paintable = !paint.HasFlag(PrivacyPaint.Card) && !paint.HasFlag(PrivacyPaint.BlurredBoxes);
                            bool allowed = mode == GpuPath.On || (mode == GpuPath.Auto && takesSurfaces);
                            bool expected = allowed && !failed && onGpu && paintable;
                            Assert.True(
                                expected == GpuPathRules.TakesGpuPath(mode, takesSurfaces, failed, onGpu, paint),
                                $"{mode}, encoder takes surfaces {takesSurfaces}, failed {failed}, on the GPU {onGpu}, needs {paint}: expected {expected}");
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void A_kind_of_paint_the_rules_do_not_name_sends_the_picture_down_the_CPU_path()
    {
        var unknown = (PrivacyPaint)64;
        Assert.False(GpuPathRules.AllPaintedOnGpu(unknown));
        Assert.False(GpuPathRules.AllPaintedOnGpu(PrivacyPaint.BlankBoxes | unknown));
        Assert.False(GpuPathRules.TakesGpuPath(GpuPath.On, encoderTakesSurfaces: true, failed: false, pictureOnGpu: true, unknown));
        Assert.True(GpuPathRules.AllPaintedOnGpu(PrivacyPaint.None));
    }

    [Theory]
    [InlineData("Auto", "Auto", true, "Auto")]
    [InlineData("Auto", "Hardware", true, "Auto")]
    [InlineData("Auto", "Auto", false, "Off")]
    [InlineData("Auto", "Software", true, "Off")]
    [InlineData("On", "Software", false, "On")]
    [InlineData("On", "Auto", true, "On")]
    [InlineData("Off", "Auto", true, "Off")]
    public void Auto_is_off_where_no_hardware_encoder_can_be_used(string asked, string encoder, bool installed, string expected) =>
        Assert.Equal(Enum.Parse<GpuPath>(expected), GpuPathRules.ForSession(Enum.Parse<GpuPath>(asked), Enum.Parse<EncoderPreference>(encoder), installed));

    [FactNeeding(Needs.MediaFoundation)]
    public void What_StreamPrivacy_says_it_paints_is_what_it_paints()
    {
        var pauses = new PauseTimeline(_clock);
        var privacy = new Privacy(_clock);
        var inset = new CameraInset(new InsetPlacement(InsetCorner.BottomRight, 25));
        using var screen = new FakeScreen(CaptureArea.ForScreen(Screen1));
        using var stream = new StreamPrivacy(screen, pauses, privacy, inset);
        new Random(5).NextBytes(new Span<byte>((void*)screen.Pixels, screen.SizeInBytes));
        byte[] picture = new ReadOnlySpan<byte>((void*)screen.Pixels, screen.SizeInBytes).ToArray();

        // Nothing to paint: every copy is the picture as it was read, byte for byte.
        Assert.Equal(PrivacyPaint.None, Decide(stream));
        Assert.Equal(picture, Copy(stream, 1));

        Redaction blank = privacy.Add(new DesktopRect(10, 10, 100, 50), RedactionKind.Display, RedactionLook.Parse("white"));
        Assert.Equal(PrivacyPaint.BlankBoxes, Decide(stream));
        Assert.NotEqual(picture, Copy(stream, 2));

        Redaction blurred = privacy.Add(new DesktopRect(200, 10, 100, 50), RedactionKind.Display, RedactionLook.Parse("blur"));
        Assert.Equal(PrivacyPaint.BlankBoxes | PrivacyPaint.BlurredBoxes, Decide(stream));
        privacy.Remove(blank.Id);
        Assert.Equal(PrivacyPaint.BlurredBoxes, Decide(stream));
        privacy.Remove(blurred.Id);
        Assert.Equal(PrivacyPaint.None, Decide(stream));
        Assert.Equal(picture, Copy(stream, 3));

        // A screen paused on its own, among others in the stream, is a blank box too: here the
        // stream has only that screen, so it shows the card instead.
        privacy.PauseScreen(1, PauseReason.Privacy);
        Assert.Equal(PrivacyPaint.Card, Decide(stream));
        privacy.PauseScreen(1, null);
        Assert.Equal(PrivacyPaint.None, Decide(stream));

        var camera = new TestPicture(320, 180, fill: 0x40);
        fixed (byte* pixels = camera.Bytes)
        {
            inset.Show((IntPtr)pixels, camera.Width, camera.Height);
        }

        Assert.Equal(PrivacyPaint.Inset, Decide(stream));
        inset.Hide();
        Assert.Equal(PrivacyPaint.None, Decide(stream));

        pauses.Begin(PauseReason.Break);
        Assert.Equal(PrivacyPaint.Card, Decide(stream));
        pauses.End();
        Assert.Equal(PrivacyPaint.None, Decide(stream));
        Assert.Equal(picture, Copy(stream, 4));
    }

    private PrivacyPaint Decide(StreamPrivacy stream)
    {
        stream.Decide(_clock.Now, out _);
        return stream.PaintFor();
    }

    private static byte[] Copy(StreamPrivacy stream, long timestamp)
    {
        IMFSample* sample = stream.Copy(timestamp, 1);
        try
        {
            return TestGpu.Bytes(sample);
        }
        finally
        {
            Com.Release(sample);
        }
    }
}
