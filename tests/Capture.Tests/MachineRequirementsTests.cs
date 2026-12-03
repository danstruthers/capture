namespace Capture.Tests;

/// <summary>
/// On a machine that sets CAPTURE_TEST_REQUIRE (the development PC), says plainly which of the
/// things it names are missing, beside the failures of the tests that needed them.
/// </summary>
public sealed class MachineRequirementsTests
{
    [Fact]
    public void The_machine_has_everything_CAPTURE_TEST_REQUIRE_names()
    {
        Assert.True(Machine.UnknownRequirements.Count == 0, $"CAPTURE_TEST_REQUIRE names {string.Join(", ", Machine.UnknownRequirements)}, which are not among: {string.Join(", ", Enum.GetNames<Needs>())}");

        string[] missing = [.. Enum.GetValues<Needs>()
            .Where(need => Machine.Required.HasFlag(need) && Machine.Missing(need) is not null)
            .Select(need => $"{need}: {Machine.Missing(need)}")];
        Assert.True(missing.Length == 0, $"CAPTURE_TEST_REQUIRE says this machine has these, but: {string.Join("; ", missing)}");
    }

    [Fact]
    public void A_test_is_skipped_only_for_what_the_machine_lacks_and_is_not_required_to_have()
    {
        foreach (Needs need in Enum.GetValues<Needs>())
        {
            string? skip = Machine.Lacks(need);
            if (Machine.Required.HasFlag(need))
            {
                Assert.Null(skip);
            }
            else
            {
                Assert.Equal(Machine.Missing(need), skip);
            }
        }
    }
}
