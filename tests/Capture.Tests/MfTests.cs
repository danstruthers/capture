using Capture.Interop;
using TerraFX.Interop.Windows;

namespace Capture.Tests;

public sealed class MfTests
{
    [Fact]
    public void Errors_are_described_in_words_followed_by_their_number()
    {
        // Media Foundation's own messages come from mferror.dll, the others from the system's table.
        foreach (HRESULT hr in new HRESULT[] { MF.MF_E_TRANSFORM_NEED_MORE_INPUT, E.E_ACCESSDENIED })
        {
            string text = Mf.Describe(hr);
            string number = $"(0x{hr.Value:X8})";
            Assert.EndsWith(number, text);
            Assert.True(text.Length > number.Length + 5, $"no words in \"{text}\"");
            Assert.DoesNotContain(".", text[..^number.Length].Trim()[^1..]);
        }

        Assert.Equal("0xA0001234", Mf.Describe(unchecked((int)0xA0001234)));
    }
}
