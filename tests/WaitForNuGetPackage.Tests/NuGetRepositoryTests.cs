// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using NuGet.Common;
using NuGet.Packaging.Core;
using NuGet.Protocol.Catalog;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using Spectre.Console.Testing;

namespace MartinCostello.WaitForNuGetPackage;

public static class NuGetRepositoryTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public static async Task WaitForPackagesAsync_Completes_If_Package_With_Any_Version_Is_Already_Published_And_Another_Is_Not()
    {
        // Arrange
        using var timeout = CreateTimeout();
        using var console = new TestConsole();

        var context = await CreateContextAsync(console, "Already.Published", "Not.Yet.Published@1.0.0");

        var search = new FakeSearchResource();
        search.Add("Already.Published", Since.AddMinutes(1), "8.6.6", "8.6.5");

        var catalog = new FakeCatalogClient();
        catalog.Pages["https://nuget.local/v3/catalog0/page0.json"] = [Details("Not.Yet.Published", "1.0.0", Since.AddMinutes(2))];
        catalog.OnPage = () => search.Add("Not.Yet.Published", Since.AddMinutes(2), "1.0.0");

        var target = CreateTarget(catalog);

        // Act
        await target.WaitForPackagesAsync(context, search, GetCatalogIndexUrl, Since, timeout.Token);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("Already.Published", "8.6.6"), ("Not.Yet.Published", "1.0.0")]);

        search.Requests.Count((p) => p is "packageid:Already.Published").ShouldBe(1, "The package should not be searched for again once found.");
        search.Requests.Count((p) => p is "packageid:Not.Yet.Published").ShouldBe(2);
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Waits_For_Catalog_If_Only_One_Version_Of_A_Package_Is_Published()
    {
        // Arrange
        using var timeout = CreateTimeout();
        using var console = new TestConsole();

        var context = await CreateContextAsync(console, "Package.Id@7.0.0", "Package.Id@8.0.0");

        var search = new FakeSearchResource();
        search.Add("Package.Id", Since.AddMinutes(-1), "8.0.0");

        var catalog = new FakeCatalogClient();
        catalog.Pages["https://nuget.local/v3/catalog0/page0.json"] = [Details("Package.Id", "7.0.0", Since.AddMinutes(1))];
        catalog.OnPage = () => search.Add("Package.Id", Since.AddMinutes(-1), "8.0.0", "7.0.0");

        var target = CreateTarget(catalog);

        // Act
        await target.WaitForPackagesAsync(context, search, GetCatalogIndexUrl, Since, timeout.Token);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("Package.Id", "8.0.0"), ("Package.Id", "7.0.0")]);

        catalog.IndexRequests.ShouldBe(1);
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Does_Not_Read_The_Catalog_If_All_Packages_Are_Published()
    {
        // Arrange
        using var timeout = CreateTimeout();
        using var console = new TestConsole();

        var context = await CreateContextAsync(console, "Package.Id@7.0.0", "package.id@8.0.0", "Other.Package");

        var search = new FakeSearchResource();
        search.Add("Package.Id", Since.AddMinutes(-1), "8.0.0", "7.0.0");
        search.Add("Other.Package", Since.AddMinutes(1), "1.2.3");

        var catalog = new FakeCatalogClient();
        var target = CreateTarget(catalog);

        // Act
        await target.WaitForPackagesAsync(
            context,
            search,
            (_) => throw new InvalidOperationException("The catalog index URL should not be requested."),
            Since,
            timeout.Token);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("Other.Package", "1.2.3"), ("Package.Id", "7.0.0"), ("package.id", "8.0.0")], ignoreOrder: true);

        catalog.IndexRequests.ShouldBe(0);
    }

    private static CancellationTokenSource CreateTimeout()
    {
        // If the packages are not found then fail the test rather than wait indefinitely
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        return timeout;
    }

    private static NuGetRepository CreateTarget(FakeCatalogClient catalog)
    {
        var timeProvider = new ImmediateTimeProvider();
        return new(new CatalogWatcher(catalog, timeProvider), timeProvider);
    }

    private static async Task<PackageWaitContext> CreateContextAsync(TestConsole console, params string[] packages)
    {
        var settings = new WaitCommandSettings() { Packages = packages };
        var context = new PackageWaitContext(console, settings);

        (await context.DiscoverPackagesAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();

        return context;
    }

    private static Task<string> GetCatalogIndexUrl(CancellationToken cancellationToken)
        => Task.FromResult(FakeCatalogClient.IndexUrl);

    private static CatalogLeafItem Details(string id, string version, DateTimeOffset timestamp) => new()
    {
        Type = CatalogLeafType.PackageDetails,
        CommitId = Guid.NewGuid().ToString(),
        CommitTimestamp = timestamp,
        PackageId = id,
        PackageVersion = version,
        Url = $"https://nuget.local/v3/catalog0/data/{id}.{version}.json",
    };

    private sealed class FakeSearchResource : PackageSearchResource
    {
        private readonly Dictionary<string, IPackageSearchMetadata> _packages = [];
        private readonly Lock _lock = new();

        public List<string> Requests { get; } = [];

        public override bool SupportsPackageTypeFiltering => false;

        public void Add(string id, DateTimeOffset published, string latest, params string[] otherVersions)
        {
            VersionInfo[] versions = [.. otherVersions.Prepend(latest).Select((p) => new VersionInfo(NuGetVersion.Parse(p)))];

            var metadata = PackageSearchMetadataBuilder
                .FromIdentity(new PackageIdentity(id, NuGetVersion.Parse(latest)))
                .WithVersions(AsyncLazy.New<IEnumerable<VersionInfo>>(versions))
                .Build();

            var package = metadata.ShouldBeOfType<PackageSearchMetadataBuilder.ClonedPackageSearchMetadata>();
            package.IsListed = true;
            package.Published = published;

            lock (_lock)
            {
                _packages[$"packageid:{id}".ToUpperInvariant()] = package;
            }
        }

        public override Task<IEnumerable<IPackageSearchMetadata>> SearchAsync(
            string searchTerm,
            SearchFilter filters,
            int skip,
            int take,
            ILogger log,
            CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                Requests.Add(searchTerm);
                return Task.FromResult<IEnumerable<IPackageSearchMetadata>>(_packages.TryGetValue(searchTerm.ToUpperInvariant(), out var package) ? [package] : []);
            }
        }
    }
}
