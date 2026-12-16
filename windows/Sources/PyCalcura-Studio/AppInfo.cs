using System.Reflection;

namespace PyCalcuraStudio;

/// Version, build number and source commit, set by the build script (see the project's AssemblyMetadata).
public static class AppInfo
{
    private static readonly Assembly Assembly = typeof(AppInfo).Assembly;

    public static string Version { get; } =
        (Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    public static int BuildNumber { get; } = int.TryParse(Metadata("PyCalcuraStudioBuildNumber"), out var number) ? number : 0;

    public static string? SourceCommit { get; } = Metadata("PyCalcuraStudioSourceCommit");

    public static string? UpdateFeed { get; } = Metadata("PyCalcuraStudioUpdateFeed");

    public static string? UpdateKey { get; } = Metadata("PyCalcuraStudioUpdateKey");

    /// "0.4.0 (123)", with the short source commit when known.
    public static string DisplayVersion =>
        SourceCommit is { Length: >= 7 } commit ? $"{Version} ({BuildNumber}, {commit[..7]})" : $"{Version} ({BuildNumber})";

    public static string? Metadata(string key) =>
        Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == key)?.Value
            is { Length: > 0 } value ? value : null;
}
