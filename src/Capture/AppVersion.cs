using System.Reflection;

namespace Capture;

/// <summary>The version the program reports: by --version, at the top of the log, and to viewers.</summary>
internal static class AppVersion
{
    /// <summary>"1.0.0+5f1c2a9": the version, and the commit it was built from when the build knew it.</summary>
    public static string Text { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
