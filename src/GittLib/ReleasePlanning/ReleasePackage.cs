using Kavics.GittLib.Models;
using NuGet.Versioning;

namespace Kavics.GittLib.ReleasePlanning;

public enum ReleaseStatus { Publish, Published, Conflict, Unknown, Invalid }

public sealed record ReleasePackage(Component Component, NuGetVersion? Target, ReleaseStatus Status,
    string? Problem = null)
{
    public string Id => Component.Id;
    public string Location => Path.GetRelativePath(Component.Project.Repository.Path, Component.Path);

    // The local suffix is opaque. Never split the suffix on dots or increment the patch number.
    public static NuGetVersion? GetTarget(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        var separator = version.IndexOf('-');
        if (separator == version.Length - 1)
            return null;
        var core = separator < 0 ? version : version[..separator];
        return NuGetVersion.TryParseStrict(core, out var target) &&
               core == target.ToNormalizedString() && !target.IsPrerelease && !target.HasMetadata
            ? target
            : null;
    }

    public static ReleasePackage Check(Component component, IReadOnlyCollection<NuGetVersion>? published)
    {
        var target = GetTarget(component.Version);
        if (target == null)
            return new(component, null, ReleaseStatus.Invalid, "Expected X.Y.Z or X.Y.Z-suffix.");
        if (published == null)
            return new(component, target, ReleaseStatus.Unknown, "Cannot verify the target version.");
        if (!published.Contains(target, VersionComparer.VersionRelease))
            return new(component, target, ReleaseStatus.Publish);
        if (component.Version.Contains('-'))
            return new(component, target, ReleaseStatus.Conflict, "The final version is already published.");
        return new(component, target, ReleaseStatus.Published);
    }
}
