namespace MangaScrapper.Core.Scrapers;

/// <summary>
/// Lightweight item returned by a provider's latest-updates feed without database/search enrichment.
/// </summary>
public sealed record LatestFeedItem(
    string Slug,
    string Title,
    string DetailUrl,
    double LatestChapterNumber,
    DateTimeOffset? PublishedAt);

/// <summary>
/// A single page of items from a provider's latest-updates feed.
/// </summary>
public sealed record LatestFeedPage(
    List<LatestFeedItem> Items,
    bool HasMore);

/// <summary>
/// Optional capability for scrapers that expose a lightweight, chronologically sorted latest-updates feed.
/// Used by <see cref="BackgroundJobs.LatestChapterScrapingJob"/> for watermark-based polling with early stop.
/// </summary>
public interface ILatestFeedWatcher
{
    Task<LatestFeedPage> FetchLatestUpdatesAsync(int page, CancellationToken ct = default);
}
