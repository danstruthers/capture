using Capture.Output;
using static Capture.Tests.SipTesting;

namespace Capture.Tests;

/// <summary>
/// What the log says when a viewer page calls through the SIP server and the STUN server (--stun)
/// has not said what this PC's address on the internet is: the page may then not reach this PC, and
/// nothing else tells the person at it why.
/// </summary>
[Collection(MediaFoundationCollection.Name)] // takes the log's output (LogLines)
public sealed class SipStunWarningTests : IDisposable
{
    private const string Token = "sip-test-token-1";

    private readonly TestStreamServers _servers = new();
    private readonly StandInRegistrar _registrar = new();

    public void Dispose()
    {
        _servers.Dispose();
        _registrar.Dispose();
    }

    [Theory]
    [InlineData("answers", 0)]
    [InlineData("is-silent", 1)]
    [InlineData("refuses", 1)]
    public void The_log_warns_of_a_page_not_told_this_pcs_address_on_the_internet(string stunServer, int warnings)
    {
        using var stun = new StandInStunServer(answersAfter: stunServer == "is-silent" ? null : TimeSpan.Zero, refuses: stunServer == "refuses");
        StreamServer server = _servers.Create(token: Token, mode: Capture.Output.VideoMode.H264, stun: stun.Url);
        using var endpoint = new SipEndpoint(new SipAccount("capture", "127.0.0.1", _registrar.Port, SipTransportKind.Tcp), server);
        endpoint.Start();
        WaitUntil(() => _registrar.Registered is not null && endpoint.IsRegistered, "the capture client to register");

        // A name of its own, as other tests' calls are in the log as well.
        string page = $"page-whose-stun-{stunServer}";
        using var log = new LogLines();
        using var caller = new SipEndpointTests.StandInCaller(_registrar, from: page);
        Assert.True(caller.Call(Token), caller.Failure);
        caller.NextOfType("state");

        Assert.Equal(warnings, log.Matching("The STUN server (--stun) did not say").Count(line => line.Contains(page, StringComparison.Ordinal)));
    }
}
