namespace Capture;

/// <summary>
/// Something that was asked for cannot be done, for a reason the person who asked can act on
/// ("Streaming is stopped, so there is nothing to pause."). The message is written for them: a
/// viewer that sent the request is shown it as it is. Any other exception while handling a request
/// is a failure of the capture client, reported as such.
/// <para>
/// It is an <see cref="InvalidOperationException"/>, so that callers that only tell "not now" from
/// failures can treat it as one; a <c>catch</c> that turns such exceptions into refusals should
/// leave this one as it is (<c>when (ex is not RefusedException)</c>).
/// </para>
/// </summary>
internal sealed class RefusedException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
