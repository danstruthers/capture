using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

/// <summary>What a failed Windows call is said to mean (<see cref="HResults"/>).</summary>
public sealed class HResultsTests
{
    [Fact]
    public void Errors_are_described_in_words_followed_by_their_number()
    {
        // Media Foundation's own messages come from mferror.dll, the others from the system's table.
        foreach (HRESULT hr in new HRESULT[] { MF.MF_E_TRANSFORM_NEED_MORE_INPUT, E.E_ACCESSDENIED })
        {
            string text = HResults.Describe(hr);
            string number = $"(0x{hr.Value:X8})";
            Assert.EndsWith(number, text);
            Assert.True(text.Length > number.Length + 5, $"no words in \"{text}\"");
            Assert.DoesNotContain(".", text[..^number.Length].Trim()[^1..]);
        }

        Assert.Equal("0xA0001234", HResults.Describe(unchecked((int)0xA0001234)));
    }

    [Fact]
    public void Errors_a_device_commonly_gives_are_said_in_plain_words()
    {
        Assert.Equal("the device was unplugged or turned off (0x88890004)", HResults.Describe(AUDCLNT.AUDCLNT_E_DEVICE_INVALIDATED));
        Assert.Equal("the device is not there (0x80070490)", HResults.Describe(Wasapi.E_NOTFOUND));
    }

    [Fact]
    public void Each_kind_of_failure_reads_as_a_sentence()
    {
        HResults.Check(default, "do nothing"); // S_OK
        Assert.Equal(
            "Could not open the playback device: the device is not there (0x80070490).",
            Assert.Throws<InvalidOperationException>(() => HResults.Check(Wasapi.E_NOTFOUND, "open the playback device")).Message);
        Assert.Matches(@"^MFStartup failed: .+ \(0x80070005\)\.$", new MfException("MFStartup", E.E_ACCESSDENIED).Message);
    }
}
