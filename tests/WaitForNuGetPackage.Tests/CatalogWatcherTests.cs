// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using NuGet.Protocol.Catalog;
using Spectre.Console.Testing;

namespace MartinCostello.WaitForNuGetPackage;

public static class CatalogWatcherTests
{
    private const string IndexUrl = FakeCatalogClient.IndexUrl;
    private const string Page0Url = "https://nuget.local/v3/catalog0/page0.json";
    private const string Page1Url = "https://nuget.local/v3/catalog0/page1.json";

    private static readonly DateTimeOffset Since = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public static async Task WaitForPackagesAsync_Finds_Package_Using_Only_The_Catalog_Pages()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var console = new TestConsole();
        var context = await CreateContextAsync(console, "Package.Id@1.2.3");

        var client = new FakeCatalogClient();
        client.Pages[Page0Url] =
        [
            Details("Other.Package", "1.0.0", Since.AddSeconds(1)),
            Details("package.id", "1.2.3", Since.AddSeconds(2)),
        ];

        var timeProvider = new ImmediateTimeProvider();
        var target = new CatalogWatcher(client, timeProvider);

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cancellationToken);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("package.id", "1.2.3")]);

        client.IndexRequests.ShouldBe(1);
        client.PageRequests.ShouldBe([Page0Url]);
        client.LeafRequests.ShouldBe(0);
        timeProvider.Delays.ShouldBeEmpty();
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Stops_Reading_The_Catalog_Once_All_Packages_Are_Found()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var console = new TestConsole();
        var context = await CreateContextAsync(console, "Package.Id@1.2.3", verbose: true);

        var client = new FakeCatalogClient();
        client.Pages[Page0Url] =
        [
            Details("Package.Id", "1.2.3", Since.AddSeconds(1)),
            Details("Not.Processed", "1.0.0", Since.AddSeconds(2)),
        ];
        client.Pages[Page1Url] =
        [
            Details("Other.Package", "1.0.0", Since.AddSeconds(3)),
        ];

        var target = new CatalogWatcher(client, new ImmediateTimeProvider());

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cancellationToken);

        // Assert
        context.AllPublished.ShouldBeTrue();
        client.PageRequests.ShouldBe([Page0Url]);
        console.Output.ShouldNotContain("Not.Processed");
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Ignores_Items_That_Are_Deleted_Or_Not_After_Since()
    {
        // Arrange
        using var console = new TestConsole();
        var context = await CreateContextAsync(console, "Package.Id");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var client = new FakeCatalogClient();
        client.Pages[Page0Url] =
        [
            Details("Package.Id", "1.0.0", Since.AddSeconds(-1)),
            Details("Package.Id", "1.0.1", Since),
            Delete("Package.Id", "1.0.2", Since.AddSeconds(1)),
        ];

        var timeProvider = new ImmediateTimeProvider() { OnDelay = cts.Cancel };
        var target = new CatalogWatcher(client, timeProvider);

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cts.Token);

        // Assert
        context.AllPublished.ShouldBeFalse();
        context.ObservedPackages.ShouldBeEmpty();
        client.LeafRequests.ShouldBe(0);
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Waits_Before_Polling_Again_And_Only_Processes_New_Items()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var console = new TestConsole();
        console.Profile.Width = 400;

        var context = await CreateContextAsync(console, "Package.Id@1.2.3", verbose: true);

        var client = new FakeCatalogClient();
        client.Pages[Page0Url] =
        [
            Details("Already.Seen", "1.0.0", Since.AddSeconds(1)),
        ];

        var timeProvider = new ImmediateTimeProvider()
        {
            OnDelay = () =>
            {
                // The first page has not changed, but a new page was added to the catalog
                client.Pages[Page1Url] =
                [
                    Details("Package.Id", "1.2.3", Since.AddSeconds(2)),
                ];
            },
        };

        var target = new CatalogWatcher(client, timeProvider);

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cancellationToken);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("Package.Id", "1.2.3")]);

        timeProvider.Delays.ShouldBe([CatalogWatcher.PollInterval]);

        client.IndexRequests.ShouldBe(2);
        client.PageRequests.ShouldBe([Page0Url, Page1Url]);
        client.LeafRequests.ShouldBe(0);

        console.Output.Split("Already.Seen").Length.ShouldBe(2, "The package should only be processed once.");
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Finds_Package_If_Commit_Spans_A_New_Page_Added_After_The_Index_Was_Read()
    {
        // Arrange
        using var console = new TestConsole();
        console.Profile.Width = 400;

        var context = await CreateContextAsync(console, "Package.Id@1.2.3", verbose: true);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var firstCommit = Since.AddSeconds(1);
        var secondCommit = Since.AddSeconds(2);

        var client = new FakeCatalogClient();
        client.Pages[Page0Url] =
        [
            Details("First.Commit", "1.0.0", firstCommit),
        ];

        client.OnPage = () =>
        {
            client.OnPage = null;

            // After the index was read, but before the page is read, a second commit fills
            // the first page and the remaining items for it are written to a new page.
            client.Pages[Page0Url].Add(Details("Second.Commit", "1.0.0", secondCommit));
            client.Pages[Page1Url] =
            [
                Details("Package.Id", "1.2.3", secondCommit),
            ];
        };

        var timeProvider = new ImmediateTimeProvider();
        timeProvider.OnDelay = () =>
        {
            // If the package is not found by the second poll it will never be found
            if (timeProvider.Delays.Count > 1)
            {
                cts.Cancel();
            }
        };

        var target = new CatalogWatcher(client, timeProvider);

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cts.Token);

        // Assert
        context.AllPublished.ShouldBeTrue();
        context.ObservedPackages.ShouldBe([("Package.Id", "1.2.3")]);

        client.IndexRequests.ShouldBe(2);
        client.PageRequests.ShouldBe([Page0Url, Page0Url, Page1Url]);

        console.Output.Split("First.Commit").Length.ShouldBe(2, "The package should only be processed once.");
        console.Output.Split("Second.Commit").Length.ShouldBe(2, "The package should only be processed once.");
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Returns_If_Cancelled_While_Waiting()
    {
        // Arrange
        using var console = new TestConsole();
        var context = await CreateContextAsync(console, "Package.Id");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var client = new FakeCatalogClient();
        var timeProvider = new ImmediateTimeProvider() { OnDelay = cts.Cancel };
        var target = new CatalogWatcher(client, timeProvider);

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cts.Token);

        // Assert
        context.AllPublished.ShouldBeFalse();
        client.IndexRequests.ShouldBe(1);
        timeProvider.Delays.ShouldBe([CatalogWatcher.PollInterval]);
    }

    [Fact]
    public static async Task WaitForPackagesAsync_Does_Not_Read_Further_Pages_If_Cancelled()
    {
        // Arrange
        using var console = new TestConsole();
        var context = await CreateContextAsync(console, "Package.Id");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var client = new FakeCatalogClient() { OnPage = cts.Cancel };
        client.Pages[Page0Url] = [Details("Other.Package", "1.0.0", Since.AddSeconds(1))];
        client.Pages[Page1Url] = [Details("Package.Id", "1.0.0", Since.AddSeconds(2))];

        var target = new CatalogWatcher(client, new ImmediateTimeProvider());

        // Act
        await target.WaitForPackagesAsync(IndexUrl, context, Since, cts.Token);

        // Assert
        context.AllPublished.ShouldBeFalse();
        client.PageRequests.ShouldBe([Page0Url]);
    }

    private static async Task<PackageWaitContext> CreateContextAsync(TestConsole console, string package, bool verbose = false)
    {
        var settings = new WaitCommandSettings() { Packages = [package], Verbose = verbose };
        var context = new PackageWaitContext(console, settings);

        (await context.DiscoverPackagesAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();

        return context;
    }

    private static CatalogLeafItem Details(string id, string version, DateTimeOffset timestamp)
        => Leaf(CatalogLeafType.PackageDetails, id, version, timestamp);

    private static CatalogLeafItem Delete(string id, string version, DateTimeOffset timestamp)
        => Leaf(CatalogLeafType.PackageDelete, id, version, timestamp);

    private static CatalogLeafItem Leaf(CatalogLeafType type, string id, string version, DateTimeOffset timestamp) => new()
    {
        Type = type,
        CommitId = Guid.NewGuid().ToString(),
        CommitTimestamp = timestamp,
        PackageId = id,
        PackageVersion = version,
        Url = $"https://nuget.local/v3/catalog0/data/{id}.{version}.json",
    };
}
