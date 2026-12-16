// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

namespace Stride.Core.Packages;

/// <summary>
/// A source repository in which some packages are not found, so that a restore takes them from another source.
/// </summary>
internal sealed class FilteredSourceRepository(PackageSource source, IEnumerable<Lazy<INuGetResourceProvider>> providers, FeedType feedType, IReadOnlySet<PackageIdentity> hiddenPackages)
    : SourceRepository(source, providers, feedType)
{
    public override Task<T?> GetResourceAsync<T>() where T : class => GetResourceAsync<T>(CancellationToken.None);

    public override async Task<T?> GetResourceAsync<T>(CancellationToken token) where T : class
    {
        var resource = await base.GetResourceAsync<T>(token);
        return resource is FindPackageByIdResource findPackageById
            ? (T)(object)new FilteredFindPackageByIdResource(findPackageById, hiddenPackages)
            : resource;
    }

    private sealed class FilteredFindPackageByIdResource(FindPackageByIdResource inner, IReadOnlySet<PackageIdentity> hiddenPackages) : FindPackageByIdResource
    {
        private bool IsHidden(string id, NuGetVersion version) => hiddenPackages.Contains(new PackageIdentity(id, version));

        public override async Task<IEnumerable<NuGetVersion>> GetAllVersionsAsync(string id, SourceCacheContext cacheContext, ILogger logger, CancellationToken cancellationToken)
            => (await inner.GetAllVersionsAsync(id, cacheContext, logger, cancellationToken)).Where(version => !IsHidden(id, version)).ToList();

        public override Task<FindPackageByIdDependencyInfo?> GetDependencyInfoAsync(string id, NuGetVersion version, SourceCacheContext cacheContext, ILogger logger, CancellationToken cancellationToken)
            => IsHidden(id, version) ? Task.FromResult<FindPackageByIdDependencyInfo?>(null) : inner.GetDependencyInfoAsync(id, version, cacheContext, logger, cancellationToken);

        public override Task<bool> CopyNupkgToStreamAsync(string id, NuGetVersion version, Stream destination, SourceCacheContext cacheContext, ILogger logger, CancellationToken cancellationToken)
            => IsHidden(id, version) ? Task.FromResult(false) : inner.CopyNupkgToStreamAsync(id, version, destination, cacheContext, logger, cancellationToken);

        public override Task<IPackageDownloader?> GetPackageDownloaderAsync(PackageIdentity packageIdentity, SourceCacheContext cacheContext, ILogger logger, CancellationToken cancellationToken)
            => hiddenPackages.Contains(packageIdentity) ? Task.FromResult<IPackageDownloader?>(null) : inner.GetPackageDownloaderAsync(packageIdentity, cacheContext, logger, cancellationToken);

        public override Task<bool> DoesPackageExistAsync(string id, NuGetVersion version, SourceCacheContext cacheContext, ILogger logger, CancellationToken cancellationToken)
            => IsHidden(id, version) ? Task.FromResult(false) : inner.DoesPackageExistAsync(id, version, cacheContext, logger, cancellationToken);
    }
}
