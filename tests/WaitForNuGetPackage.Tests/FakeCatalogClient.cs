// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using NuGet.Protocol.Catalog;

namespace MartinCostello.WaitForNuGetPackage;

internal sealed class FakeCatalogClient : ICatalogClient
{
    public const string IndexUrl = "https://nuget.local/v3/catalog0/index.json";

    public Dictionary<string, List<CatalogLeafItem>> Pages { get; } = [];

    public int IndexRequests { get; private set; }

    public List<string> PageRequests { get; } = [];

    public int LeafRequests { get; private set; }

    public Action? OnPage { get; set; }

    public Task<CatalogIndex> GetIndexAsync(string indexUrl)
    {
        indexUrl.ShouldBe(IndexUrl);
        IndexRequests++;

        var items = Pages
            .Select((p) => new CatalogPageItem() { Url = p.Key, Count = p.Value.Count, CommitTimestamp = p.Value.Max((i) => i.CommitTimestamp) })
            .ToList();

        return Task.FromResult(new CatalogIndex() { Count = items.Count, Items = items });
    }

    public Task<CatalogPage> GetPageAsync(string pageUrl)
    {
        PageRequests.Add(pageUrl);
        OnPage?.Invoke();

        var items = Pages[pageUrl];

        return Task.FromResult(new CatalogPage() { Count = items.Count, Items = [.. items], Parent = IndexUrl });
    }

    public Task<CatalogLeaf> GetLeafAsync(string leafUrl)
    {
        LeafRequests++;
        throw new NotSupportedException("Catalog leaves should not be requested.");
    }

    public Task<PackageDeleteCatalogLeaf> GetPackageDeleteLeafAsync(string leafUrl)
    {
        LeafRequests++;
        throw new NotSupportedException("Catalog leaves should not be requested.");
    }

    public Task<PackageDetailsCatalogLeaf> GetPackageDetailsLeafAsync(string leafUrl)
    {
        LeafRequests++;
        throw new NotSupportedException("Catalog leaves should not be requested.");
    }
}
