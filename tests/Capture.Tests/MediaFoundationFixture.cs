using Capture.Interop;

namespace Capture.Tests;

/// <summary>
/// Starts Media Foundation once for the tests that use it and keeps them from running in parallel.
/// On a machine without it nothing is started: the tests that need it are skipped
/// (<see cref="Needs.MediaFoundation"/>), and the others in the collection still run.
/// </summary>
public sealed class MediaFoundationFixture : IDisposable
{
    private readonly bool _started = Machine.HasMediaFoundation;

    public MediaFoundationFixture()
    {
        if (_started)
        {
            Mf.Startup();
        }
    }

    public void Dispose()
    {
        if (_started)
        {
            Mf.Shutdown();
        }
    }
}

[CollectionDefinition(Name)]
public sealed class MediaFoundationCollection : ICollectionFixture<MediaFoundationFixture>
{
    public const string Name = "Media Foundation";
}
