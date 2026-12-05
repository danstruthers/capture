using Capture.Video;
using static Capture.Tests.FakeWindows;

namespace Capture.Tests;

/// <summary>The privacy rules (--privacy-rule): how they are written, which windows they match, and what they want done.</summary>
public sealed class PrivacyRuleTests
{
    private static readonly DesktopRect Somewhere = new(100, 100, 800, 600);

    [Fact]
    public void A_rule_is_an_action_then_patterns_for_the_window_title_and_the_program()
    {
        PrivacyRule redact = PrivacyRule.Parse(" Redact:PCI/blur ;  window = *Payment* ; process=chrome ");
        Assert.Equal((PrivacyRuleAction.Redact, RedactionKind.Pci, new RedactionLook(RedactionVideo.Blur), "*Payment*", "chrome"), (redact.Action, redact.Kind, redact.Look, redact.Window, redact.Process));
        Assert.Equal("redact:pci/blur; window=*Payment*; process=chrome", redact.Text);

        PrivacyRule pause = PrivacyRule.Parse("pause; process=keepass.exe");
        Assert.Equal((PrivacyRuleAction.Pause, PauseReason.Privacy, null as string), (pause.Action, pause.Reason, pause.Window));
        Assert.Equal("pause:privacy; process=keepass.exe", pause.Text);
        Assert.Equal((RedactionKind.Display, default(RedactionLook)), (PrivacyRule.Parse("redact; window=x").Kind, PrivacyRule.Parse("redact; window=x").Look));
        Assert.Equal(PauseReason.Pci, PrivacyRule.Parse("pause:pci; window=x").Reason);

        string[] wrong = ["redact", "hide; window=x", "pause:soon; window=x", "pause/blur; window=x", "redact:secret; window=x", "redact; title=x", "redact; window=", "redact; window=a; window=b", "redact:pci/pink; window=x"];
        Assert.All(wrong, text => Assert.Throws<FormatException>(() => PrivacyRule.Parse(text)));
    }

    [Fact]
    public void A_window_matches_when_every_pattern_given_does_in_any_letter_case()
    {
        WindowInfo payment = Window(1, "Checkout - Payment details - Google Chrome", "chrome.exe", Somewhere);

        Assert.True(PrivacyRule.Parse("redact; window=*payment*").Matches(payment));
        Assert.True(PrivacyRule.Parse("redact; process=CHROME").Matches(payment)); // .exe may be left out
        Assert.True(PrivacyRule.Parse("redact; process=chr?me.exe; window=Checkout*").Matches(payment));
        Assert.False(PrivacyRule.Parse("redact; window=Payment*").Matches(payment)); // the whole title has to match
        Assert.False(PrivacyRule.Parse("redact; window=*Payment*; process=msedge").Matches(payment));
        Assert.False(PrivacyRule.Parse("redact; process=chrome.ex").Matches(payment));
    }

    [Fact]
    public void A_window_to_capture_is_named_the_same_way_or_by_its_title_alone()
    {
        WindowInfo payment = Window(1, "Checkout - Payment details - Google Chrome", "chrome.exe", Somewhere);

        Assert.True(WindowMatch.Parse("*payment*", bareTitle: true).Matches(payment));
        Assert.True(WindowMatch.Parse("window=Checkout*; process=chrome", bareTitle: true).Matches(payment));
        Assert.Equal("window=Checkout*; process=chrome", WindowMatch.Parse("process=chrome; window=Checkout*").ToString());
        Assert.Throws<FormatException>(() => WindowMatch.Parse("*payment*")); // a rule's patterns are always named
        Assert.Throws<FormatException>(() => WindowMatch.Parse(" ; ", bareTitle: true));
    }

    [Fact]
    public void Pause_rules_look_at_the_foreground_window_and_redact_rules_at_every_window()
    {
        PrivacyRule[] rules =
        [
            PrivacyRule.Parse("pause:pci; process=keepass"),
            PrivacyRule.Parse("pause:break; window=*Lunch*"),
            PrivacyRule.Parse("redact:pci; window=*Payment*"),
        ];
        WindowInfo vault = Window(1, "Passwords - KeePass", "keepass.exe", Somewhere);
        WindowInfo payment = Window(2, "Payment", "chrome.exe", new DesktopRect(0, 0, 400, 300));
        WindowInfo otherPayment = Window(3, "Old payment", "msedge.exe", new DesktopRect(500, 0, 400, 300));

        PrivacyRuleOutcome nothing = PrivacyRuleOutcome.Evaluate(rules, [vault, payment]);
        Assert.Null(nothing.Pause); // the vault is open, but not in the foreground
        Assert.Equal([2], nothing.Redactions.Select(redaction => (int)redaction.Window));

        PrivacyRuleOutcome both = PrivacyRuleOutcome.Evaluate(rules, [vault with { IsForeground = true }, payment, otherPayment]);
        Assert.Same(rules[0], both.Pause);
        Assert.Equal([(2, "Payment", new DesktopRect(0, 0, 400, 300)), (3, "Old payment", new DesktopRect(500, 0, 400, 300))],
            both.Redactions.Select(redaction => ((int)redaction.Window, redaction.Title, redaction.Area)));
    }

    [Fact]
    public void A_rules_redaction_keeps_its_id_while_it_follows_its_window_and_nobody_can_remove_it()
    {
        var privacy = new Privacy(new MediaClock());
        PrivacyRule rule = PrivacyRule.Parse("redact:pci; window=*Payment*");
        Redaction manual = privacy.Add(new DesktopRect(0, 0, 50, 50), RedactionKind.Display);

        (IReadOnlyList<Redaction> began, IReadOnlyList<Redaction> ended) = privacy.SetRuled([new RuleRedaction(rule, 7, "Payment", new DesktopRect(10, 10, 300, 200))]);
        Redaction first = Assert.Single(began);
        Assert.Empty(ended);
        Assert.Equal(("redact:pci; window=*Payment*", true, RedactionAudio.Mute), (first.Rule, first.Fixed, first.Audio));
        Assert.Equal(RedactionAudio.Mute, privacy.Audio);

        // Moved: the same redaction, somewhere else; nothing began or ended.
        (began, ended) = privacy.SetRuled([new RuleRedaction(rule, 7, "Payment", new DesktopRect(40, 10, 300, 200))]);
        Assert.Empty(began);
        Assert.Empty(ended);
        Assert.Equal((first.Id, new DesktopRect(40, 10, 300, 200)), (privacy.Screens.Redactions.Single(redaction => redaction.Rule is not null).Id, privacy.Screens.Redactions.Single(redaction => redaction.Rule is not null).Area));

        Assert.Throws<InvalidOperationException>(() => privacy.Remove(first.Id));
        Assert.Equal(1, privacy.Clear()); // only the one a person made
        Assert.DoesNotContain(privacy.Screens.Redactions, redaction => redaction.Id == manual.Id);

        (_, ended) = privacy.SetRuled([]);
        Assert.Equal(first.Id, Assert.Single(ended).Id);
        Assert.Empty(privacy.Screens.Redactions);
        Assert.Equal(RedactionAudio.None, privacy.Audio);
    }
}
