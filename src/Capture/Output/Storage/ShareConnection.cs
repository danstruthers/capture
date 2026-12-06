using System.ComponentModel;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Capture.Output.Storage;

/// <summary>
/// Connects this Windows session to a share as another account (--copy-user), the way
/// <c>net use \\server\share /user:...</c> does without a drive letter; a seam, so that tests
/// never connect to a real share.
/// </summary>
internal interface IShareConnector
{
    /// <summary>Connects to the share (<c>\\server\share</c>) as the user; returns 0, or the Windows error code (WNetAddConnection2).</summary>
    int Connect(string share, string user, string password);

    /// <summary>Ends a connection <see cref="Connect"/> made.</summary>
    void Disconnect(string share);
}

/// <summary>The account --copy-user names for a share, with its password from the environment, and how to connect with it.</summary>
/// <param name="Share">The share to connect to, <c>\\server\share</c>.</param>
/// <param name="User">The account: <c>DOMAIN\user</c>, <c>user@domain</c> or <c>SERVER\user</c>.</param>
/// <param name="Password">Its password, from <see cref="RecordingStores.SharePasswordVariable"/>. Never logged.</param>
/// <param name="Connector">How to connect: <see cref="WindowsShareConnector"/>, unless a test says otherwise.</param>
internal sealed record ShareLogin(string Share, string User, string Password, IShareConnector Connector)
{
    /// <summary>Leaves the password out, should the record ever be logged.</summary>
    public override string ToString() => $"{User} at {Share}";
}

/// <summary>Connects with WNetAddConnection2, as a connection without a drive letter that is not remembered after sign-out.</summary>
internal sealed unsafe class WindowsShareConnector : IShareConnector
{
    /// <summary>WNetAddConnection2's flag for a connection that is not remembered.</summary>
    private const uint ConnectTemporary = 0x4;

    /// <summary>The one instance: it keeps nothing of its own.</summary>
    public static WindowsShareConnector Instance { get; } = new();

    /// <inheritdoc/>
    public int Connect(string share, string user, string password)
    {
        fixed (char* remote = share)
        fixed (char* name = user)
        fixed (char* secret = password)
        {
            var resource = new NETRESOURCEW { dwType = RESOURCETYPE_DISK, lpRemoteName = remote };
            return (int)WNetAddConnection2W(&resource, secret, name, ConnectTemporary);
        }
    }

    /// <inheritdoc/>
    public void Disconnect(string share)
    {
        fixed (char* remote = share)
        {
            _ = WNetCancelConnection2W(remote, 0, false);
        }
    }

    /// <summary>Windows' words for an error code.</summary>
    public static string Describe(int error) => error == NO_ERROR ? "no error" : new Win32Exception(error).Message;
}
