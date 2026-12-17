using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

namespace Kavics.GittLib.ReleasePlanning;

public interface IPackageFeed
{
    Task<IReadOnlyCollection<NuGetVersion>> GetVersionsAsync(string packageId, CancellationToken token);
}

public sealed class PackageFeed : IPackageFeed, IDisposable
{
    public const string DefaultSource = "https://api.nuget.org/v3/index.json";

    private readonly FindPackageByIdResource? _local;
    private readonly Lazy<SourceRepository>? _remote;
    private readonly SourceCacheContext _cache = new() { NoCache = true };

    public PackageFeed(string source)
    {
        if (Directory.Exists(source))
        {
            // A local simulation needs neither HTTP providers nor user-wide proxy settings.
            var folder = new PackageSource(Path.GetFullPath(source));
            _local = FeedTypeUtility.GetFeedType(folder) == FeedType.FileSystemV3
                ? new LocalV3FindPackageByIdResource(folder)
                : new LocalV2FindPackageByIdResource(folder);
            return;
        }
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Expected an HTTPS NuGet source or an existing package directory.");

        _remote = new(() => Repository.Factory.GetCoreV3(source));
    }

    public async Task<IReadOnlyCollection<NuGetVersion>> GetVersionsAsync(string packageId, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var resource = _local ?? await _remote!.Value.GetResourceAsync<FindPackageByIdResource>(timeout.Token);
        var versions = await resource.GetAllVersionsAsync(packageId, _cache, NullLogger.Instance, timeout.Token);
        return versions.ToArray();
    }

    public void Dispose() => _cache.Dispose();
}
