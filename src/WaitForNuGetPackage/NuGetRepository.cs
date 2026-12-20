// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Collections.Concurrent;
using NuGet.Protocol;
using NuGet.Protocol.Catalog;
using NuGet.Protocol.Core.Types;

namespace MartinCostello.WaitForNuGetPackage;

internal sealed class NuGetRepository(
    CatalogWatcher catalog,
    TimeProvider timeProvider)
{
    internal const string DefaultServiceIndexUrl = "https://api.nuget.org/v3/index.json";

    private const string CatalogResourceType = "Catalog/3.0.0";

    private static readonly TimeSpan IndexPollInterval = TimeSpan.FromSeconds(10);

    public async Task WaitForPackagesAsync(
        PackageWaitContext context,
        WaitCommandSettings settings,
        CancellationToken cancellationToken)
    {
        DateTimeOffset utcNow = timeProvider.GetUtcNow();
        DateTimeOffset publishedSince = utcNow.Add(-(settings.Since ?? TimeSpan.Zero));

        var repository = Repository.Factory.GetCoreV3(settings.ServiceIndexUrl ?? DefaultServiceIndexUrl);
        var search = await repository.GetResourceAsync<PackageSearchResource>(cancellationToken) ?? throw new InvalidOperationException("The package search resource could not be found.");

        await WaitForPackagesAsync(
            context,
            search,
            async (token) =>
            {
                var serviceIndex = await repository.GetResourceAsync<ServiceIndexResourceV3>(token);
                return serviceIndex?.GetServiceEntryUri(CatalogResourceType)?.AbsoluteUri ?? throw new InvalidOperationException($"The service index does not contain resource '{CatalogResourceType}'.");
            },
            publishedSince,
            cancellationToken);
    }

    internal async Task WaitForPackagesAsync(
        PackageWaitContext context,
        PackageSearchResource search,
        Func<CancellationToken, Task<string>> getCatalogIndexUrl,
        DateTimeOffset publishedSince,
        CancellationToken cancellationToken)
    {
        if (await AllPackagesArePublishedAsync(context, search, publishedSince, cancellationToken))
        {
            // All the packages are already published.
            return;
        }

        // Any packages already found by the search are indexed by definition,
        // so only the packages that are observed in the catalog need to be waited for.
        int alreadyIndexed = context.ObservedPackages.Count;

        var catalogIndexUrl = await getCatalogIndexUrl(cancellationToken);

        await catalog.WaitForPackagesAsync(catalogIndexUrl, context, publishedSince, cancellationToken);

        if (context.AllPublished)
        {
            await Parallel.ForEachAsync(
                context.ObservedPackages.Skip(alreadyIndexed),
                cancellationToken,
                async (package, token) => await WaitForIndexAsync(search, package.Id, package.Version, token));
        }
    }

    private static async Task<string?> FindPublishedVersionAsync(
        PackageSearchResource resource,
        string packageId,
        string packageVersion,
        DateTimeOffset? publishedSince,
        CancellationToken cancellationToken)
    {
        var searchTerm = $"packageid:{packageId}";
        var filters = new SearchFilter(includePrerelease: true);
        var skip = 0;
        var take = 1;

        var results = await resource.SearchAsync(
            searchTerm,
            filters,
            skip,
            take,
            NuGet.Common.NullLogger.Instance,
            cancellationToken);

        foreach (var result in results)
        {
            if (string.Equals(result.Identity.Id, packageId, StringComparison.OrdinalIgnoreCase))
            {
                bool correctVersion =
                    string.Equals(result.Identity.Version.ToNormalizedString(), packageVersion, StringComparison.OrdinalIgnoreCase) ||
                    (packageVersion is DesiredNuGetPackage.AnyVersion && result.Published >= publishedSince);

                if (correctVersion && result.IsListed)
                {
                    return result.Identity.Version.ToNormalizedString();
                }

                // By default only the latest version is returned, so need
                // to fetch the rest if the queried version is not the latest.
                var versions = await result.GetVersionsAsync();

                foreach (var version in versions)
                {
                    var normalized = version.Version.ToNormalizedString();

                    if (string.Equals(normalized, packageVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        return normalized;
                    }
                }
            }
        }

        return null;
    }

    private static async Task WaitForIndexAsync(
        PackageSearchResource resource,
        string packageId,
        string packageVersion,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (await FindPublishedVersionAsync(resource, packageId, packageVersion, null, cancellationToken) is not null)
            {
                break;
            }

            await Task.Delay(IndexPollInterval, cancellationToken);
        }
    }

    private static async Task<bool> AllPackagesArePublishedAsync(
        PackageWaitContext context,
        PackageSearchResource resource,
        DateTimeOffset publishedSince,
        CancellationToken cancellationToken)
    {
        var desired = context.DesiredPackages;
        var published = new ConcurrentBag<(DesiredNuGetPackage Package, string Version)>();

        await Parallel.ForEachAsync(
            desired,
            cancellationToken,
            async (package, token) =>
            {
                // Record the version that was actually found so that packages requested
                // without a specific version are not observed as the "any version" wildcard.
                if (await FindPublishedVersionAsync(resource, package.Id, package.Version, publishedSince, token) is { } version)
                {
                    published.Add((package, version));
                }
            });

        foreach ((var package, var version) in published)
        {
            context.MarkPublished(package, version);
        }

        return published.Count == desired.Count;
    }
}
