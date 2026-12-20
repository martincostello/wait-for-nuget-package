// Copyright (c) Martin Costello, 2024. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using NuGet.Protocol.Catalog;

namespace MartinCostello.WaitForNuGetPackage;

/// <summary>
/// A class that watches the NuGet catalog for packages being published. This class cannot be inherited.
/// </summary>
/// <remarks>
/// Only the catalog index and its pages are read. The items in a catalog page already contain
/// the ID, version and commit timestamp of each package, which is everything that is needed
/// to match a package, so the (much more numerous) catalog leaf documents are never downloaded.
/// </remarks>
internal sealed class CatalogWatcher(
    ICatalogClient client,
    TimeProvider timeProvider)
{
    /// <summary>
    /// The period of time to wait before polling the catalog again when no new matching packages were found.
    /// </summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits for the packages that are pending for the specified context to appear in the NuGet catalog as an asynchronous operation.
    /// </summary>
    /// <param name="catalogIndexUrl">The URL of the NuGet catalog index.</param>
    /// <param name="context">The context to process the catalog's items with.</param>
    /// <param name="publishedSince">The exclusive lower bound of the commit timestamps to consider.</param>
    /// <param name="cancellationToken">The <see cref="CancellationToken"/> to use.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation which completes when
    /// either all of the pending packages have been observed or cancellation is requested.
    /// </returns>
    public async Task WaitForPackagesAsync(
        string catalogIndexUrl,
        PackageWaitContext context,
        DateTimeOffset publishedSince,
        CancellationToken cancellationToken)
    {
        // The cursor is intentionally only held in memory - each run starts from the "since" window
        var cursor = publishedSince;

        while (!cancellationToken.IsCancellationRequested && !context.AllPublished)
        {
            var minCommitTimestamp = cursor;
            var index = await client.GetIndexAsync(catalogIndexUrl);

            foreach (var pageItem in index.GetPagesInBounds(minCommitTimestamp, DateTimeOffset.MaxValue))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var page = await client.GetPageAsync(pageItem.Url);

                // The page may have been committed to again since the index was read. Only process the items that
                // the index knew about so that the cursor is not advanced to a commit that the index did not contain.
                // Otherwise any items for that commit in a page that was added to the catalog after the index was read
                // would be skipped by the next poll, as the cursor is an exclusive lower bound for the commit timestamp.
                foreach (var leaf in page.GetLeavesInBounds(minCommitTimestamp, pageItem.CommitTimestamp, excludeRedundantLeaves: false))
                {
                    if (leaf.CommitTimestamp > cursor)
                    {
                        cursor = leaf.CommitTimestamp;
                    }

                    if (leaf.Type is CatalogLeafType.PackageDetails && context.Process(leaf) && context.AllPublished)
                    {
                        // There is no need to read the rest of the catalog
                        return;
                    }
                }
            }

            // Everything currently in the catalog has been processed, so wait for more items to be
            // committed rather than immediately downloading the (multi-megabyte) catalog index again.
            await Task.Delay(PollInterval, timeProvider, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
