using Capture.Video;

namespace Capture.Tests;

/// <summary>The picture a stream shows while the recording is paused.</summary>
public sealed class PauseCardTests
{
    private const int Width = TestFrames.Width;
    private const int Height = TestFrames.Height;

    [Fact]
    public void The_card_is_the_last_picture_darkened_with_the_text_in_white_across_the_middle()
    {
        using var source = new FakeFrameSource(); // mid grey, 0x80
        using var card = new PauseCard(Width, Height);

        Assert.True(card.Show(PauseReason.Pci, source));

        TestPicture shown = Shown(card);
        Assert.Equal(0x80 * 77 >> 8, shown[0, 0]); // a corner: darkened, no text
        Assert.Equal(0, shown.WhitePixels(shown.Rows(0, Height / 4)));     // nothing above the text
        Assert.True(shown.WhitePixels(shown.Rows(Height / 3, Height / 2)) > 500, "no PAUSED across the middle");
        Assert.True(shown.WhitePixels(shown.Rows(Height / 2, Height * 2 / 3)) > 50, "no reason beneath it");
    }

    [Fact]
    public void Without_a_picture_yet_the_card_is_black()
    {
        using var source = new FakeFrameSource { HasPicture = false };
        using var card = new PauseCard(Width, Height);

        card.Show(PauseReason.Manual, source);

        Assert.Equal(0, Shown(card)[0, 0]);
    }

    [Fact]
    public void Only_a_new_card_has_to_be_sent_and_after_it_the_picture()
    {
        using var source = new FakeFrameSource();
        using var card = new PauseCard(Width, Height);

        Assert.False(card.Hide());
        Assert.True(card.Show(PauseReason.Manual, source));
        Assert.False(card.Show(PauseReason.Manual, source));

        // Another reason: the same darkened picture, with other text.
        TestPicture manual = Shown(card);
        Assert.True(card.Show(PauseReason.Break, source));
        Assert.Equal(PauseReason.Break, card.Showing);
        Assert.Equal(manual[0, 0], Shown(card)[0, 0]);
        Assert.NotEqual(manual.Bytes, Shown(card).Bytes);

        Assert.True(card.Hide());
        Assert.Null(card.Showing);
    }

    private static TestPicture Shown(PauseCard card) => TestPicture.Copy(card.Pixels, Width, Height);
}
