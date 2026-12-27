using System.ComponentModel;
using Hangfire;
using MangaScrapper.Core.Common.Abstractions;
using MangaScrapper.Core.Persistence;
using MangaScrapper.Core.Persistence.Documents;
using MangaScrapper.Core.Repositories;
using MangaScrapper.Core.Scrapers;
using MangaScrapper.Core.Utils;
using MangaScrapper.Core.ValueObjects;
using MongoDB.Driver;

namespace MangaScrapper.Core.BackgroundJobs;

public class MeiliSyncJob(
    IServiceProvider serviceProvider,
    ILogger<MeiliSyncJob> logger)
{
    [Queue("default")]
    [DisplayName("Sync Manga to Meilisearch")]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("Starting Meilisearch sync job...");
        using var scope = serviceProvider.CreateScope();
        var meilisearchService = scope.ServiceProvider.GetRequiredService<Services.MeilisearchService>();
        await meilisearchService.SyncAllAsync(ct);
        logger.LogInformation("Meilisearch sync job completed.");
    }
}

public class DeleteMangaJob(
    IServiceProvider serviceProvider,
    ILogger<DeleteMangaJob> logger,
    Microsoft.Extensions.Options.IOptions<Configuration.ScrapperSettings> settings)
{
    private readonly string _imageStoragePath = Path.IsPathRooted(settings.Value.ImageStoragePath)
        ? settings.Value.ImageStoragePath
        : Path.Combine(Directory.GetCurrentDirectory(), settings.Value.ImageStoragePath);

    [Queue("default")]
    [DisplayName("Deleting Manga: {1}")]
    public async Task ExecuteAsync(Guid mangaId, string mangaTitle, CancellationToken ct)
    {
        logger.LogInformation("Starting deletion for manga: {MangaTitle} (ID: {MangaId})", mangaTitle, mangaId);

        using var scope = serviceProvider.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IMangaRepository>();
        var meilisearch = scope.ServiceProvider.GetRequiredService<Services.MeilisearchService>();
        var qdrant = scope.ServiceProvider.GetRequiredService<Services.QdrantService>();

        var manga = await repo.GetByIdAsync(MangaId.From(mangaId), ct);
        if (manga == null)
        {
            logger.LogWarning("Manga with ID {MangaId} not found. It might have been deleted already.", mangaId);
            return;
        }

        var cleanTitle = GetCleanTitle(manga.Title);
        var mangaDir = Path.Combine(_imageStoragePath, cleanTitle);

        if (Directory.Exists(mangaDir))
        {
            try { Directory.Delete(mangaDir, true); logger.LogInformation("Deleted directory: {MangaDir}", mangaDir); }
            catch (Exception ex) { logger.LogError(ex, "Error deleting directory: {MangaDir}", mangaDir); }
        }

        if (!string.IsNullOrEmpty(manga.LocalImageUrl))
        {
            var thumbnailPath = Path.Combine(_imageStoragePath, manga.LocalImageUrl);
            if (File.Exists(thumbnailPath))
            {
                try { File.Delete(thumbnailPath); logger.LogInformation("Deleted thumbnail: {ThumbnailPath}", thumbnailPath); }
                catch (Exception ex) { logger.LogError(ex, "Error deleting thumbnail: {ThumbnailPath}", thumbnailPath); }
            }
        }

        // Delete from all stores
        await repo.DeleteAsync(MangaId.From(mangaId), ct);
        await meilisearch.DeleteMangaAsync(mangaId, ct);
        await qdrant.DeleteMangaAsync(mangaId, ct);

        logger.LogInformation("Finished deletion for manga: {MangaTitle}", mangaTitle);
    }

    private static string GetCleanTitle(string title)
    {
        var invalidChars = Path.GetInvalidFileNameChars().Union(new[] { '?', '*', ':', '|', '<', '>', '"' }).ToArray();
        var cleaned = string.Concat(title.Split(invalidChars)).TrimEnd('.', ' ');
        return string.IsNullOrEmpty(cleaned) ? "manga" : cleaned;
    }
}

public class SyncMangaBakaJob(
    IServiceProvider serviceProvider,
    ILogger<SyncMangaBakaJob> logger)
{
    [Queue("default")]
    [DisplayName("Sync All Library to MangaBaka Metadata")]
    [DisableConcurrentExecution(timeoutInSeconds: 3600)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("Starting full library MangaBaka metadata sync...");

        using var scope = serviceProvider.CreateScope();
        var mangaRepository = scope.ServiceProvider.GetRequiredService<IMangaRepository>();
        var externalMetadataService = scope.ServiceProvider.GetRequiredService<IExternalMetadataService>();
        var mangaExternalRepository = scope.ServiceProvider.GetRequiredService<IMangaExternalRepository>();

        var mangas = await mangaRepository.GetAllAsync(ct);
        logger.LogInformation("Found {Count} manga in library to sync with MangaBaka.", mangas.Count);

        var updatedCount = 0;
        var skippedCount = 0;

        foreach (var manga in mangas)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                var results = await externalMetadataService.SearchMangaBakaAsync(manga.Title, manga.MangaBakaId, ct);
                if (results.Count == 0)
                {
                    skippedCount++;
                    await Task.Delay(300, ct);
                    continue;
                }

                Aggregates.Manga? matched = null;
                if (manga.MangaBakaId.HasValue && manga.MangaBakaId.Value > 0)
                    matched = results.FirstOrDefault(r => r.MangaBakaId == manga.MangaBakaId);

                matched ??= results.FirstOrDefault(r =>
                    (manga.AnilistId.HasValue && manga.AnilistId.Value > 0 && r.AnilistId == manga.AnilistId) ||
                    (manga.MalId != 0 && r.MalId == manga.MalId) ||
                    StringHelper.IsSimilar(r.Title, manga.Title) ||
                    StringHelper.CalculateSimilarity(r.Title, manga.Title) >= 0.8 ||
                    r.Synonyms.Any(s => StringHelper.IsSimilar(s, manga.Title) || StringHelper.CalculateSimilarity(s, manga.Title) >= 0.85));

                if (matched == null)
                {
                    skippedCount++;
                    await Task.Delay(300, ct);
                    continue;
                }

                manga.UpdateFromExternalMetadata(matched);
                await mangaRepository.UpdateAsync(manga, ct);

                try
                {
                    await mangaExternalRepository.IndexMangaAsync(manga, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to re-index manga {Id} to Meilisearch during MangaBaka sync.", manga.Id.Value);
                }

                try
                {
                    await mangaExternalRepository.UpsertMangaAsync(manga, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to upsert manga {Id} to Qdrant during MangaBaka sync.", manga.Id.Value);
                }

                updatedCount++;
                await Task.Delay(300, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to sync MangaBaka metadata for '{Title}' (MangaBakaId: {MangaBakaId}).", manga.Title, manga.MangaBakaId);
                skippedCount++;
            }
        }

        logger.LogInformation(
            "Completed full library MangaBaka sync. Updated: {UpdatedCount}, Skipped: {SkippedCount}, Total: {TotalCount}.",
            updatedCount,
            skippedCount,
            mangas.Count);
    }
}

public sealed record LibraryMangaIndexEntry(
    Guid MangaId,
    string Title,
    string? Url,
    double CurrentChapterNumber);

public sealed record WatcherEnqueueCandidate(
    string MangaId,
    string Title,
    string DetailUrl,
    double LatestChapterNumber,
    double CurrentChapterNumber);

public static class LatestChapterWatcherLogic
{
    public static string NormalizeSlug(string? urlOrSlug)
    {
        if (string.IsNullOrWhiteSpace(urlOrSlug)) return string.Empty;

        var trimmed = urlOrSlug.Trim();
        string path;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            path = uri.AbsolutePath;
        }
        else
        {
            var qIdx = trimmed.IndexOfAny(['?', '#']);
            path = qIdx >= 0 ? trimmed[..qIdx] : trimmed;
        }

        path = path.Trim('/');
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments[^1].Trim().ToLowerInvariant();
    }

    public static string NormalizeTitle(string? title) =>
        string.IsNullOrWhiteSpace(title)
            ? string.Empty
            : string.Join(' ', title.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static (List<LatestFeedItem> NewItems, bool ReachedWatermark, DateTime? MaxPublishedAtUtc) FilterPageByWatermark(
        IEnumerable<LatestFeedItem> pageItems,
        DateTime? watermarkUtc)
    {
        var newItems = new List<LatestFeedItem>();
        var reachedWatermark = false;
        DateTime? maxPublishedAt = watermarkUtc;

        foreach (var item in pageItems)
        {
            var itemUtc = item.PublishedAt?.UtcDateTime;
            if (itemUtc.HasValue)
            {
                if (!maxPublishedAt.HasValue || itemUtc.Value > maxPublishedAt.Value)
                    maxPublishedAt = itemUtc.Value;

                if (watermarkUtc.HasValue && itemUtc.Value <= watermarkUtc.Value)
                {
                    reachedWatermark = true;
                    break;
                }
            }

            newItems.Add(item);
        }

        return (newItems, reachedWatermark, maxPublishedAt);
    }

    public static List<WatcherEnqueueCandidate> FindMatchesToEnqueue(
        IEnumerable<LatestFeedItem> feedItems,
        IEnumerable<LibraryMangaIndexEntry> libraryEntries)
    {
        var bySlug = new Dictionary<string, LibraryMangaIndexEntry>(StringComparer.OrdinalIgnoreCase);
        var byTitle = new Dictionary<string, LibraryMangaIndexEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in libraryEntries)
        {
            var slug = NormalizeSlug(entry.Url);
            if (!string.IsNullOrEmpty(slug) && !bySlug.ContainsKey(slug))
                bySlug[slug] = entry;

            var title = NormalizeTitle(entry.Title);
            if (!string.IsNullOrEmpty(title) && !byTitle.ContainsKey(title))
                byTitle[title] = entry;
        }

        var matched = new List<WatcherEnqueueCandidate>();
        var seenMangaIds = new HashSet<Guid>();

        foreach (var item in feedItems)
        {
            if (item.LatestChapterNumber <= 0) continue;

            LibraryMangaIndexEntry? entry = null;
            var slug = NormalizeSlug(item.Slug);
            if (!string.IsNullOrEmpty(slug))
                bySlug.TryGetValue(slug, out entry);

            if (entry == null)
            {
                var title = NormalizeTitle(item.Title);
                if (!string.IsNullOrEmpty(title))
                    byTitle.TryGetValue(title, out entry);
            }

            if (entry == null) continue;
            if (item.LatestChapterNumber <= entry.CurrentChapterNumber) continue;
            if (!seenMangaIds.Add(entry.MangaId)) continue;

            matched.Add(new WatcherEnqueueCandidate(
                MangaId: entry.MangaId.ToString(),
                Title: entry.Title,
                DetailUrl: item.DetailUrl,
                LatestChapterNumber: item.LatestChapterNumber,
                CurrentChapterNumber: entry.CurrentChapterNumber));
        }

        return matched;
    }
}

public class ExtractMangaChapterJob(
    IServiceProvider serviceProvider,
    ILogger<ExtractMangaChapterJob> logger)
{
    [Queue("default")]
    [DisplayName("Extract Latest Chapters: {2} ({0})")]
    public async Task ExecuteAsync(string provider, string mangaId, string title, string detailUrl, CancellationToken ct)
    {
        using var scope = serviceProvider.CreateScope();
        var scrapperService = scope.ServiceProvider.GetKeyedService<IScrapperService>(provider.ToLowerInvariant());
        if (scrapperService == null)
        {
            logger.LogWarning("Provider {Provider} is not supported for chapter extraction.", provider);
            return;
        }

        logger.LogInformation("Extracting latest chapters for {Title} on {Provider}", title, provider);
        await scrapperService.ExtractManga(detailUrl, ct, false, mangaId);
    }
}

public class LatestChapterScrapingJob(
    IServiceProvider serviceProvider,
    ILogger<LatestChapterScrapingJob> logger)
{
    [Queue("default")]
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task ExecuteAsync(int scrapLastTotalPage, string provider, CancellationToken ct)
    {
        var providerKey = provider.ToLowerInvariant();
        using var scope = serviceProvider.CreateScope();

        var scrapperService = scope.ServiceProvider.GetKeyedService<IScrapperService>(providerKey);
        if (scrapperService == null)
        {
            logger.LogWarning("Provider {Provider} is not supported.", provider);
            return;
        }

        if (scrapperService is ILatestFeedWatcher feedWatcher)
        {
            await ExecuteWatcherAsync(scope.ServiceProvider, feedWatcher, providerKey, Math.Max(1, scrapLastTotalPage), ct);
            return;
        }

        for (int p = 1; p <= scrapLastTotalPage; p++)
        {
            var searchItems = await scrapperService.SearchManga(new Configuration.SearchRequest { Page = p }, ct);
            foreach (var item in searchItems)
            {
                if (item.MangaId != null && item.LatestChapterNumber > item.CurrentChapterNumber)
                {
                    logger.LogInformation("Found new chapter for {Title} on {Provider}", item.Title, provider);
                    try { await scrapperService.ExtractManga(item.DetailUrl, ct, false, item.MangaId); }
                    catch (Exception ex) { logger.LogError(ex, "Failed to extract new chapters for {Title}", item.Title); }
                }
            }
        }
    }

    private async Task ExecuteWatcherAsync(
        IServiceProvider scopedProvider,
        ILatestFeedWatcher feedWatcher,
        string providerKey,
        int maxPages,
        CancellationToken ct)
    {
        var dbContext = scopedProvider.GetRequiredService<MangaMongoDbContext>();
        var backgroundJobClient = scopedProvider.GetRequiredService<IBackgroundJobClient>();

        var state = await dbContext.WatcherStates
            .Find(x => x.Provider == providerKey)
            .FirstOrDefaultAsync(ct);

        var watermarkUtc = state?.LastSeenPublishedAt;
        var nextWatermarkUtc = watermarkUtc;
        var newFeedItems = new List<LatestFeedItem>();
        var pagesScanned = 0;

        for (var p = 1; p <= maxPages; p++)
        {
            var page = await feedWatcher.FetchLatestUpdatesAsync(p, ct);
            pagesScanned++;

            if (page.Items.Count == 0) break;

            var (pageNewItems, reachedWatermark, maxPublishedAtUtc) =
                LatestChapterWatcherLogic.FilterPageByWatermark(page.Items, watermarkUtc);

            newFeedItems.AddRange(pageNewItems);

            if (maxPublishedAtUtc.HasValue && (!nextWatermarkUtc.HasValue || maxPublishedAtUtc.Value > nextWatermarkUtc.Value))
                nextWatermarkUtc = maxPublishedAtUtc.Value;

            if (reachedWatermark || !page.HasMore) break;
        }

        var enqueuedCount = 0;
        if (newFeedItems.Count > 0)
        {
            var libraryDocs = await dbContext.Mangas
                .Find(Builders<MangaDocument>.Filter.Empty)
                .Project(m => new
                {
                    m.Id,
                    m.Title,
                    m.Url,
                    ChapterNumbers = m.Chapters.Select(c => c.Number)
                })
                .ToListAsync(ct);

            var libraryEntries = libraryDocs.Select(m => new LibraryMangaIndexEntry(
                m.Id,
                m.Title,
                m.Url,
                m.ChapterNumbers.Any() ? m.ChapterNumbers.Max() : 0));

            var matches = LatestChapterWatcherLogic.FindMatchesToEnqueue(newFeedItems, libraryEntries);
            foreach (var match in matches)
            {
                logger.LogInformation(
                    "Watcher detected new chapter {LatestChapter} (current {CurrentChapter}) for {Title} on {Provider}. Enqueueing extraction job.",
                    match.LatestChapterNumber,
                    match.CurrentChapterNumber,
                    match.Title,
                    providerKey);

                backgroundJobClient.Enqueue<ExtractMangaChapterJob>(
                    job => job.ExecuteAsync(providerKey, match.MangaId, match.Title, match.DetailUrl, CancellationToken.None));
                enqueuedCount++;
            }
        }

        var updatedState = new WatcherStateDocument
        {
            Provider = providerKey,
            LastSeenPublishedAt = nextWatermarkUtc,
            LastCheckedAt = DateTime.UtcNow,
            LastPagesScanned = pagesScanned,
            LastEnqueuedCount = enqueuedCount
        };

        await dbContext.WatcherStates.ReplaceOneAsync(
            x => x.Provider == providerKey,
            updatedState,
            new ReplaceOptions { IsUpsert = true },
            ct);

        logger.LogInformation(
            "Watcher completed for {Provider}: scanned {Pages} page(s), {NewItems} new feed item(s), enqueued {Enqueued} job(s), watermark={Watermark}.",
            providerKey,
            pagesScanned,
            newFeedItems.Count,
            enqueuedCount,
            nextWatermarkUtc);
    }
}
