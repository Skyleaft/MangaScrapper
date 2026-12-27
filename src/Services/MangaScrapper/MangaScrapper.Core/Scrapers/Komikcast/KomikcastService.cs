using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;
using HtmlAgilityPack;
using MangaScrapper.Core.Aggregates;
using MangaScrapper.Core.Configuration;
using MangaScrapper.Core.Repositories;
using MangaScrapper.Core.Services;
using MangaScrapper.Core.Utils;
using MangaScrapper.Core.ValueObjects;
using Microsoft.AspNetCore.WebUtilities;
using NovaStack.Infrastructure.Messaging;

namespace MangaScrapper.Core.Scrapers.Komikcast;

public class KomikcastService : ScrapperServiceBase
{
    protected override string ProviderKey => "komikcast";

    private HtmlDocument? _detailDoc;
    private int _currentTotalViews;

    public KomikcastService(
        HttpClient httpClient,
        IMangaRepository mangaRepo,
        IEventBus eventBus,
        IServiceScopeFactory scopeFactory,
        IOptions<ScrapperSettings> settings,
        SemaphoreSlim semaphore,
        MeilisearchService meilisearchService,
        QdrantService qdrantService,
        ILoggerFactory loggerFactory,
        FlareSolverrService flareSolverrService)
        : base(httpClient, mangaRepo, eventBus, scopeFactory, settings, semaphore, meilisearchService, qdrantService, loggerFactory, flareSolverrService)
    {
        LoadProvider("komikcast-provider.json");
    }

    private string BaseUrl => Provider.BaseUrl.TrimEnd('/');

    public static string NormalizeDetailUrl(string url, string baseUrl = "https://v2.komikcast.ac")
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        var trimmed = url.Trim();
        var cleanBase = baseUrl.TrimEnd('/');

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return $"{cleanBase}{trimmed}";
        }

        if (trimmed.StartsWith("index.php?", StringComparison.OrdinalIgnoreCase))
        {
            return $"{cleanBase}/{trimmed}";
        }

        return $"{cleanBase}/index.php?comic={Uri.EscapeDataString(trimmed.Trim('/'))}";
    }

    public static string ResolveAbsoluteUrl(string url, string baseUrl = "https://v2.komikcast.ac")
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        var decoded = HttpUtility.HtmlDecode(url).Trim();
        var cleanBase = baseUrl.TrimEnd('/');

        if (decoded.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + decoded;
        }

        if (decoded.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            decoded.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return decoded;
        }

        if (decoded.StartsWith("/", StringComparison.Ordinal))
        {
            return $"{cleanBase}{decoded}";
        }

        return $"{cleanBase}/{decoded}";
    }

    public static string NormalizeStatus(string? rawStatus)
    {
        var value = TextSanitizer.SanitizeSingleLine(rawStatus);
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        return value.ToLowerInvariant() switch
        {
            "berjalan" or "ongoing" => "Ongoing",
            "tamat" or "completed" or "selesai" => "Completed",
            "hiatus" => "Hiatus",
            "dropped" => "Dropped",
            _ => value
        };
    }

    public static int ParseViewCount(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return 0;

        var text = HttpUtility.HtmlDecode(rawText).Trim().ToLowerInvariant();
        var match = Regex.Match(text, @"(\d+(?:[.,]\d+)?)\s*(rb|k|jt|m)?");
        if (!match.Success) return 0;

        var numStr = match.Groups[1].Value;
        var unit = match.Groups[2].Value;

        if (!string.IsNullOrEmpty(unit))
        {
            numStr = numStr.Replace(',', '.');
            if (!double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                return 0;

            var multiplier = unit switch
            {
                "rb" or "k" => 1_000d,
                "jt" or "m" => 1_000_000d,
                _ => 1d
            };

            return (int)Math.Round(val * multiplier);
        }

        // Plain integer with optional thousand separators
        var digitsOnly = Regex.Replace(numStr, @"[.,]", "");
        return int.TryParse(digitsOnly, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    public static List<(string PrimaryUrl, string FallbackUrl)> ExtractChapterImageUrls(
        HtmlDocument doc,
        string baseUrl = "https://v2.komikcast.ac",
        string? customSelector = null)
    {
        var selector = !string.IsNullOrWhiteSpace(customSelector)
            ? customSelector
            : "//div[contains(@class,'reading-pages')]/img[@data-reader-src or @data-source-src]";

        var nodes = doc.DocumentNode.SelectNodes(selector)
            ?? doc.DocumentNode.SelectNodes("//div[contains(@class,'reading-pages')]/img")
            ?? doc.DocumentNode.SelectNodes("//div[contains(@class,'reading-pages')]//noscript/img");

        var results = new List<(string PrimaryUrl, string FallbackUrl)>();
        if (nodes == null) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var img in nodes)
        {
            var sourceSrc = img.GetAttributeValue("data-source-src", string.Empty);
            var readerSrc = img.GetAttributeValue("data-reader-src", string.Empty);
            var proxySrc = img.GetAttributeValue("data-proxy-src", string.Empty);
            var fallbackAttr = img.GetAttributeValue("data-fallback-src", string.Empty);
            var plainSrc = img.GetAttributeValue("src", string.Empty);

            var rawPrimary = FirstNonEmpty(sourceSrc, readerSrc, proxySrc, fallbackAttr, plainSrc);
            var rawFallback = FirstNonEmpty(proxySrc, readerSrc, fallbackAttr, plainSrc);

            if (string.IsNullOrWhiteSpace(rawPrimary) ||
                rawPrimary.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var primaryUrl = ResolveAbsoluteUrl(rawPrimary, baseUrl);
            var fallbackUrl = !string.IsNullOrWhiteSpace(rawFallback)
                ? ResolveAbsoluteUrl(rawFallback, baseUrl)
                : primaryUrl;

            if (seen.Add(primaryUrl))
            {
                results.Add((primaryUrl, fallbackUrl));
            }
        }

        return results;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return string.Empty;
    }

    protected override Manga ExtractMangaMetadata(string url)
    {
        var fullUrl = NormalizeDetailUrl(url, BaseUrl);
        _detailDoc = GetHtml(fullUrl).GetAwaiter().GetResult();
        _currentTotalViews = 0;

        var root = _detailDoc.DocumentNode;

        var title = TextSanitizer.SanitizeSingleLine(
            root.SelectSingleNode(Provider.MangaSelectors.Title)?.InnerText
            ?? root.SelectSingleNode("//h1[@id='series-title']")?.InnerText
            ?? root.SelectSingleNode("//h1")?.InnerText);

        var author = TextSanitizer.SanitizeSingleLine(
            root.SelectSingleNode(Provider.MangaSelectors.Author)?.InnerText
            ?? root.SelectSingleNode("//p[contains(@class,'series-author')]")?.InnerText
            ?? root.SelectSingleNode("//dl[contains(@class,'series-facts')]//dt[text()='Penulis']/following-sibling::dd")?.InnerText);

        var type = TextSanitizer.SanitizeSingleLine(
            root.SelectSingleNode(Provider.MangaSelectors.Type)?.InnerText
            ?? root.SelectSingleNode("//dl[contains(@class,'series-facts')]//dt[text()='Format']/following-sibling::dd")?.InnerText);

        var statusRaw = root.SelectSingleNode(Provider.MangaSelectors.Status)?.InnerText
            ?? root.SelectSingleNode("//dl[contains(@class,'series-facts')]//dt[text()='Status']/following-sibling::dd")?.InnerText;
        var status = NormalizeStatus(statusRaw);

        var descNode = root.SelectSingleNode(Provider.MangaSelectors.Description)
            ?? root.SelectSingleNode("//p[@id='series-synopsis']")
            ?? root.SelectSingleNode("//p[contains(@class,'synopsis')]");
        var description = TextSanitizer.SanitizeDescription(descNode);

        var rawCover = root.SelectSingleNode(Provider.MangaSelectors.Thumbnail)?.GetAttributeValue("src", string.Empty)
            ?? root.SelectSingleNode("//img[contains(@class,'detail-cover')]")?.GetAttributeValue("src", string.Empty)
            ?? string.Empty;
        var imageUrl = ResolveAbsoluteUrl(rawCover, BaseUrl);

        var genres = root.SelectNodes(Provider.MangaSelectors.Genres)
            ?.Select(n => TextSanitizer.SanitizeSingleLine(n.InnerText))
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        var ratingText = root.SelectSingleNode("//strong[@data-rating-average]")?.InnerText?.Trim();
        var rating = double.TryParse(ratingText?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedRating)
            ? parsedRating
            : 0;

        var viewsText = root.SelectSingleNode("//div[contains(@class,'series-statistics')]//div[span[contains(.,'Dibaca')]]/strong")?.InnerText;
        _currentTotalViews = ParseViewCount(viewsText);

        return Manga.Create(
            title: title,
            author: author,
            type: !string.IsNullOrWhiteSpace(type) ? CultureInfo.CurrentCulture.TextInfo.ToTitleCase(type.ToLowerInvariant()) : string.Empty,
            source: ProviderKey,
            genres: genres,
            description: description,
            imageUrl: imageUrl,
            rating: rating,
            status: status);
    }

    private static List<int> GenerateChapterViews(int totalViews, int chapterCount)
    {
        if (chapterCount <= 0) return [];
        if (totalViews <= 0) return Enumerable.Repeat(0, chapterCount).ToList();

        var rand = new Random();
        var weights = new double[chapterCount];
        for (int i = 0; i < chapterCount; i++)
        {
            var baseWeight = chapterCount - i;
            weights[i] = baseWeight * (0.7 + rand.NextDouble() * 0.6);
        }

        var weightSum = weights.Sum();
        var views = weights
            .Select(w => (int)Math.Floor(w / weightSum * totalViews))
            .ToList();

        var diff = totalViews - views.Sum();
        for (int i = 0; i < diff; i++)
        {
            views[rand.Next(chapterCount)]++;
        }

        return views;
    }

    protected override Task<List<Chapter>> ExtractChaptersMetadata(CancellationToken ct = default)
    {
        var chapters = new List<Chapter>();
        if (_detailDoc == null) return Task.FromResult(chapters);

        var rows = _detailDoc.DocumentNode.SelectNodes(Provider.ChapterSelectors.Rows)
            ?? _detailDoc.DocumentNode.SelectNodes("//div[contains(@class,'chapter-grid')]//a[contains(@class,'chapter-row')]");

        if (rows == null || rows.Count == 0) return Task.FromResult(chapters);

        var viewsGenerated = GenerateChapterViews(_currentTotalViews, rows.Count);
        var viewIndex = rows.Count - 1;

        foreach (var row in rows)
        {
            var href = row.GetAttributeValue("href", string.Empty);
            if (string.IsNullOrWhiteSpace(href))
            {
                href = row.SelectSingleNode(Provider.ChapterSelectors.Link)?.GetAttributeValue("href", string.Empty) ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(href)) continue;

            var link = ResolveAbsoluteUrl(href, BaseUrl);

            var numAttr = row.GetAttributeValue("data-number", string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(numAttr))
            {
                var chapText = row.SelectSingleNode(Provider.ChapterSelectors.ChapterText)?.InnerText ?? row.InnerText;
                numAttr = Regex.Match(chapText ?? string.Empty, @"\d+(?:\.\d+)?").Value;
            }

            if (!double.TryParse(numAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out var chapterNumber))
                continue;

            var timeNode = row.SelectSingleNode(Provider.ChapterSelectors.UploadDate) ?? row.SelectSingleNode(".//time");
            var uploadDate = DateTime.MinValue;
            if (timeNode != null)
            {
                var dateTimeAttr = timeNode.GetAttributeValue("datetime", string.Empty);
                if (DateTimeOffset.TryParse(dateTimeAttr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                {
                    uploadDate = dto.UtcDateTime;
                }
                else if (DateTime.TryParse(timeNode.InnerText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                {
                    uploadDate = dt;
                }
            }

            var totalView = viewIndex >= 0 ? viewsGenerated[viewIndex] : 0;
            viewIndex--;

            chapters.Add(new Chapter(
                id: ChapterId.New(),
                number: chapterNumber,
                link: link,
                chapterProvider: Provider.ProviderName,
                chapterProviderIcon: Provider.ProviderIcon,
                language: DefaultIndonesianLanguage,
                totalView: totalView,
                uploadDate: uploadDate));
        }

        return Task.FromResult(chapters);
    }

    public override async Task<Chapter> GetChapterPage(
        string mangaTitle,
        Chapter chapter,
        CancellationToken ct = default,
        Func<int, int, Task>? onProgress = null)
    {
        var url = chapter.Link;
        if (string.IsNullOrWhiteSpace(url)) return chapter;

        var fullUrl = ResolveAbsoluteUrl(url, BaseUrl);
        var chapterDoc = await GetHtml(fullUrl, ct: ct);

        var images = ExtractChapterImageUrls(chapterDoc, BaseUrl, Provider.PageSelectors.Images);
        if (images.Count == 0) return chapter;

        var total = images.Count;
        var completed = 0;
        if (onProgress != null && total > 0)
        {
            await onProgress(0, total);
        }

        var downloadTasks = images.Select(async (imgInfo, index) =>
        {
            var primaryUrl = imgInfo.PrimaryUrl;
            var fallbackUrl = imgInfo.FallbackUrl;

            await Semaphore.WaitAsync(ct);
            try
            {
                var result = await DownloadAndConvertToWebP(
                    mangaTitle,
                    chapter.Number.ToString(CultureInfo.InvariantCulture),
                    primaryUrl,
                    index + 1,
                    ct);

                if (result.isFallback && !string.Equals(primaryUrl, fallbackUrl, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var retryResult = await DownloadAndConvertToWebP(
                            mangaTitle,
                            chapter.Number.ToString(CultureInfo.InvariantCulture),
                            fallbackUrl,
                            index + 1,
                            ct);

                        if (!retryResult.isFallback)
                        {
                            result = retryResult;
                            primaryUrl = fallbackUrl;
                        }
                    }
                    catch
                    {
                        // Keep primary result if retry also fails
                    }
                }

                var current = Interlocked.Increment(ref completed);
                if (onProgress != null)
                {
                    await onProgress(current, total);
                }

                return (Index: index, Page: new Page(Guid.CreateVersion7(), primaryUrl, result.path, result.size, result.width, result.height, result.isFallback));
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to download/convert image at index {Index} for {MangaTitle} (Komikcast)", index, mangaTitle);
                throw;
            }
            finally
            {
                Semaphore.Release();
            }
        });

        var results = await Task.WhenAll(downloadTasks);
        var orderedPages = results
            .OrderBy(r => r.Index)
            .Where(r => r.Page != null)
            .Select(r => r.Page!)
            .ToList();

        chapter.AddPages(orderedPages);
        return chapter;
    }

    public override async Task<List<SearchItem>> SearchManga(SearchRequest request, CancellationToken ct)
    {
        var queryParams = new List<KeyValuePair<string, string?>>
        {
            new("page", "catalog"),
            new("sort", "updated"),
            new("p", Math.Max(1, request.Page).ToString(CultureInfo.InvariantCulture))
        };

        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            queryParams.Add(new("q", request.Keyword.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(request.Type))
        {
            queryParams.Add(new("type", request.Type.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            var mappedStatus = request.Status.Trim().ToLowerInvariant() switch
            {
                "ongoing" => "Berjalan",
                "completed" => "Tamat",
                "hiatus" => "Hiatus",
                _ => request.Status.Trim()
            };
            queryParams.Add(new("status", mappedStatus));
        }

        if (request.Genres != null && request.Genres.Count > 0)
        {
            foreach (var genre in request.Genres.Where(g => !string.IsNullOrWhiteSpace(g)))
            {
                queryParams.Add(new("genres[]", genre.Trim()));
            }
        }

        var fullUrl = QueryHelpers.AddQueryString($"{BaseUrl}/index.php", queryParams);
        var doc = await GetHtml(fullUrl, ct: ct);

        var cards = doc.DocumentNode.SelectNodes("//div[contains(@class,'explore-grid')]//article[contains(@class,'explore-card')]");
        var results = new List<SearchItem>();
        if (cards == null) return results;

        foreach (var card in cards)
        {
            try
            {
                var linkNode = card.SelectSingleNode(".//h2/a") ?? card.SelectSingleNode(".//a[contains(@class,'explore-cover')]");
                var titleNode = card.SelectSingleNode(".//h2/a");
                var imgNode = card.SelectSingleNode(".//a[contains(@class,'explore-cover')]//img");
                var formatNode = card.SelectSingleNode(".//span[contains(@class,'explore-format')]");
                var metaSpans = card.SelectNodes(".//p[contains(@class,'explore-meta')]/span");

                var detailHref = linkNode?.GetAttributeValue("href", string.Empty) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(detailHref)) continue;

                var item = new SearchItem
                {
                    Title = TextSanitizer.SanitizeSingleLine(titleNode?.InnerText),
                    DetailUrl = ResolveAbsoluteUrl(detailHref, BaseUrl),
                    Thumbnail = ResolveAbsoluteUrl(imgNode?.GetAttributeValue("src", string.Empty) ?? string.Empty, BaseUrl),
                    Type = TextSanitizer.SanitizeSingleLine(formatNode?.InnerText),
                    Genre = string.Empty
                };

                if (metaSpans != null && metaSpans.Count > 0)
                {
                    var chapterMatch = Regex.Match(metaSpans[0].InnerText, @"\d+(?:\.\d+)?");
                    if (chapterMatch.Success &&
                        double.TryParse(chapterMatch.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var latestChap))
                    {
                        item.LatestChapterNumber = latestChap;
                    }

                    if (metaSpans.Count > 1)
                    {
                        item.LastUpdateText = TextSanitizer.SanitizeSingleLine(metaSpans[1].InnerText);
                    }
                }

                results.Add(item);
            }
            catch
            {
                // skip item error biar tidak crash
            }
        }

        await Task.WhenAll(results.Select(item => EnrichSearchItemAsync(item, ct)));
        return results;
    }
}
