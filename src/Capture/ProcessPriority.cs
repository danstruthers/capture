using System.ComponentModel;
using System.Diagnostics;

namespace Capture;

/// <summary>The priority capture runs at while it records and streams (--priority).</summary>
internal enum ProcessPriority
{
    /// <summary>
    /// Above normal, so that other programs keeping every processor busy cannot starve the
    /// recording. Media Foundation's converter and encoder do most of their work on threads of
    /// their own, as libvpx does, and those take the process's priority.
    /// </summary>
    Above,

    /// <summary>Normal, as other programs run: when they keep every processor busy, the stream gets only its share.</summary>
    Normal,
}

/// <summary>Puts capture's process at the priority <see cref="ProcessPriority"/> asks for.</summary>
internal static class ProcessPriorities
{
    /// <summary>
    /// Raises the process to above normal for <see cref="ProcessPriority.Above"/>, if it runs at
    /// normal. A process started at another priority (start /low, /high) keeps it: someone chose it.
    /// If Windows refuses, says so and carries on at normal priority.
    /// </summary>
    public static void Apply(ProcessPriority priority)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (Target(priority, process.PriorityClass) is { } target)
            {
                process.PriorityClass = target;
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            Log.Warn($"Could not raise capture's priority above normal ({e.Message}); while other programs keep every processor busy, the recording can fall behind.");
        }
    }

    /// <summary>The priority class to change to, if any, from <paramref name="current"/>.</summary>
    internal static ProcessPriorityClass? Target(ProcessPriority priority, ProcessPriorityClass current) =>
        priority == ProcessPriority.Above && current == ProcessPriorityClass.Normal ? ProcessPriorityClass.AboveNormal : null;
}
