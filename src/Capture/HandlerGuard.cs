namespace Capture;

/// <summary>
/// Calls a producer's handlers (the session's, which pass frames on to the recorder and the
/// viewers) so that one that throws cannot stop the producer: that frame is lost to the handlers,
/// and the next one goes out as usual. The first failure is logged in full, and after that only
/// the count, at 10, 100, 1000, ... failures, so that a lasting fault does not flood the log.
/// </summary>
/// <param name="what">What the handlers are for, as the log names it: "The audio frame handler".</param>
internal sealed class HandlerGuard(string what)
{
    private long _failures;

    /// <summary>How many calls have thrown.</summary>
    public long Failures => Interlocked.Read(ref _failures);

    public void Invoke<T>(Action<T>? handler, T value)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch (Exception ex)
        {
            long failures = Interlocked.Increment(ref _failures);
            if (failures == 1)
            {
                Log.Error($"{what} failed: {ex.Message} Carrying on; further failures are only counted.", ex);
            }
            else if (IsPowerOfTen(failures))
            {
                Log.Error($"{what} has failed {failures} times; the last: {ex.Message}");
            }
        }
    }

    private static bool IsPowerOfTen(long n)
    {
        while (n >= 10 && n % 10 == 0)
        {
            n /= 10;
        }

        return n == 1;
    }
}
