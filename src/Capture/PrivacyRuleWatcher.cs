namespace Capture;

/// <summary>
/// Carries out the privacy rules (--privacy-rule) while the capture runs: looks at the windows
/// whenever one may have changed (and every second besides, in case Windows did not say), at most
/// ten times a second, and brings the capture in line with what the rules want
/// (<see cref="PrivacyRuleOutcome"/>):
/// <list type="bullet">
/// <item>Redactions over the windows that redact rules match, following them as they move
/// (<see cref="PrivacyControl.ApplyRules"/>).</item>
/// <item>When a window a pause rule matches comes to the foreground while recording, the
/// recording is paused for the rule's reason; when no such window is in the foreground any more,
/// it is resumed, but only if it is still paused for that reason. A pause or resume made by a
/// person in between is left alone: the rule acts again only when the foreground window
/// changes.</item>
/// </list>
/// Each change is logged, and the recordings' event logs say which rule asked for it.
/// <para>Threads: a thread of its own does the looking and applying.</para>
/// </summary>
internal sealed class PrivacyRuleWatcher : IDisposable
{
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(100);

    private readonly IReadOnlyList<PrivacyRule> _rules;
    private readonly IWindowSource _windows;
    private readonly PrivacyControl _privacy;
    private readonly Func<PauseReason, bool> _pause;
    private readonly Action<PauseReason> _resume;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly IDisposable _watch;
    private volatile bool _stopping;
    private string? _lastProblem;

    /// <param name="pause">Pauses the recording for a reason if it is being recorded (and not paused); returns whether it did.</param>
    /// <param name="resume">Resumes the recording if it is still paused for this reason.</param>
    public PrivacyRuleWatcher(IReadOnlyList<PrivacyRule> rules, IWindowSource windows, PrivacyControl privacy, Func<PauseReason, bool> pause, Action<PauseReason> resume)
    {
        _rules = rules;
        _windows = windows;
        _privacy = privacy;
        _pause = pause;
        _resume = resume;
        _thread = new Thread(Run) { IsBackground = true, Name = "privacy-rules" };
        _watch = windows.Watch(() => _wake.Set());
        _thread.Start();
        Log.Info($"Privacy rules: {string.Join("; ", rules.Select(rule => $"\"{rule}\""))}.");
    }

    /// <summary>Stops watching the windows, and ends the thread that applies the rules, waiting for up to 2 s. What the rules redacted or paused stays as it is.</summary>
    public void Dispose()
    {
        _stopping = true;
        _watch.Dispose();
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        PrivacyRule? foregroundRule = null; // the pause rule that applied the last time
        PrivacyRule? pausedBy = null;       // the pause rule that paused the recording, while it stands
        while (!_stopping)
        {
            try
            {
                PrivacyRuleOutcome outcome = PrivacyRuleOutcome.Evaluate(_rules, _windows.List());
                using (RequestContext.Asking("the privacy rules"))
                {
                    _privacy.ApplyRules(outcome.Redactions);
                }

                if (outcome.Pause != foregroundRule)
                {
                    foregroundRule = outcome.Pause;
                    if (pausedBy is { } previous)
                    {
                        pausedBy = null;
                        using (RequestContext.Asking($"the privacy rule \"{previous}\""))
                        {
                            _resume(previous.Reason);
                        }
                    }

                    if (outcome.Pause is { } rule)
                    {
                        using (RequestContext.Asking($"the privacy rule \"{rule}\""))
                        {
                            pausedBy = _pause(rule.Reason) ? rule : null;
                        }
                    }
                }

                _lastProblem = null;
            }
            catch (Exception ex) when (!_stopping)
            {
                if (ex.Message != _lastProblem)
                {
                    _lastProblem = ex.Message;
                    Log.Warn($"The privacy rules could not be applied: {ex.Message}", ex);
                }
            }

            Thread.Sleep(MinInterval);
            _wake.WaitOne(RecheckInterval);
        }
    }
}
