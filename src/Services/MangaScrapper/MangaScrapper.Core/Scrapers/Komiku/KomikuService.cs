using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Web;
using HtmlAgilityPack;
using MangaScrapper.Core.Aggregates;
using MangaScrapper.Core.Configuration;
using MangaScrapper.Core.Repositories;
using MangaScrapper.Core.Services;
using MangaScrapper.Core.Utils;
using MangaScrapper.Core.ValueObjects;
using NovaStack.Infrastructure.Messaging;

namespace MangaScrapper.Core.Scrapers.Komiku;

public class KomikuService : ScrapperServiceBase, ILatestFeedWatcher
{
    protected override string ProviderKey => "komiku";

    private string? _currentSlug;
    private int _currentTotalViews;

    public KomikuService(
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
        LoadProvider("komiku-provider.json");
    }

    private string BaseUrl => Provider.BaseUrl.TrimEnd('/');

    public static string ExtractMangaSlug(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;

        var trimmed = url.Trim();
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

        // Supports /manga/{slug}, /komik/{slug}, or plain {slug}
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 &&
            (segments[0].Equals("manga", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("komik", StringComparison.OrdinalIgnoreCase)))
        {
            return segments[1];
        }

        return segments[^1];
    }

    public static (string MangaSlug, string ChapterNumber) ExtractChapterRef(string url, double fallbackNumber = 0)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return (string.Empty, fallbackNumber > 0 ? fallbackNumber.ToString(CultureInfo.InvariantCulture) : string.Empty);
        }

        var trimmed = url.Trim();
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

        // Flat URL format used by komiku.to: /{slug}-chapter-{number}
        var flatMatch = Regex.Match(path, @"^(?:manga/|komik/)?(?<slug>[^/]+)-chapter-(?<num>\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase);
        if (flatMatch.Success)
        {
            return (flatMatch.Groups["slug"].Value, flatMatch.Groups["num"].Value);
        }

        // Nested URL format fallback: /{slug}/chapter-{number}
        var nestedMatch = Regex.Match(path, @"^(?:manga/|komik/)?(?<slug>[^/]+)/chapter-(?<num>\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase);
        if (nestedMatch.Success)
        {
            return (nestedMatch.Groups["slug"].Value, nestedMatch.Groups["num"].Value);
        }

        return (string.Empty, fallbackNumber > 0 ? fallbackNumber.ToString(CultureInfo.InvariantCulture) : string.Empty);
    }

    public static string ExtractThumbnailUrl(KomikuThumbnail? thumbnail)
    {
        if (thumbnail?.Variants == null || thumbnail.Variants.Count == 0)
            return string.Empty;

        var firstUrl = thumbnail.Variants.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
        return ThumbnailHelper.RemoveQueryString(firstUrl);
    }

    public static string ExtractRichText(JsonElement? element)
    {
        if (element == null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return string.Empty;

        var el = element.Value;
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString()?.Trim() ?? string.Empty;

        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                return textProp.GetString() ?? string.Empty;

            if (el.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var child in contentProp.EnumerateArray())
                {
                    var childText = ExtractRichText(child);
                    if (!string.IsNullOrWhiteSpace(childText))
                        parts.Add(childText);
                }

                var isDoc = el.TryGetProperty("type", out var typeProp) &&
                            typeProp.ValueKind == JsonValueKind.String &&
                            string.Equals(typeProp.GetString(), "doc", StringComparison.OrdinalIgnoreCase);

                return string.Join(isDoc ? "\n\n" : string.Empty, parts).Trim();
            }
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var child in el.EnumerateArray())
            {
                var childText = ExtractRichText(child);
                if (!string.IsNullOrWhiteSpace(childText))
                    parts.Add(childText);
            }

            return string.Join("\n\n", parts).Trim();
        }

        return string.Empty;
    }

    private static string ExtractCreatorName(JsonElement? creator)
    {
        if (creator == null || creator.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return string.Empty;

        var el = creator.Value;
        if (el.ValueKind == JsonValueKind.String)
            return TextSanitizer.SanitizeSingleLine(el.GetString());

        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                return TextSanitizer.SanitizeSingleLine(nameProp.GetString());
            if (el.TryGetProperty("display_name", out var displayProp) && displayProp.ValueKind == JsonValueKind.String)
                return TextSanitizer.SanitizeSingleLine(displayProp.GetString());
            if (el.TryGetProperty("username", out var userProp) && userProp.ValueKind == JsonValueKind.String)
                return TextSanitizer.SanitizeSingleLine(userProp.GetString());
        }

        return string.Empty;
    }

    protected override Manga ExtractMangaMetadata(string url)
    {
        _currentSlug = ExtractMangaSlug(url);
        _currentTotalViews = 0;

        if (string.IsNullOrWhiteSpace(_currentSlug))
        {
            return Manga.Create(
                title: string.Empty,
                author: string.Empty,
                type: string.Empty,
                source: ProviderKey,
                genres: [],
                description: string.Empty,
                imageUrl: string.Empty);
        }

        var apiUrl = $"{BaseUrl}/api/comics/{Uri.EscapeDataString(_currentSlug)}";
        var response = GetFromJsonAsync<KomikuComicDetailResponse>(apiUrl).GetAwaiter().GetResult();
        var comic = response?.Comic;

        if (comic == null)
        {
            return Manga.Create(
                title: string.Empty,
                author: string.Empty,
                type: string.Empty,
                source: ProviderKey,
                genres: [],
                description: string.Empty,
                imageUrl: string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(comic.Slug))
        {
            _currentSlug = comic.Slug;
        }

        _currentTotalViews = comic.Stats?.ViewsTotal ?? 0;

        var title = TextSanitizer.SanitizeSingleLine(comic.Title);
        var author = ExtractCreatorName(comic.Creator);
        var description = new[] { comic.Synopsis, comic.Summary, ExtractRichText(comic.About) }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))
            ?.Trim() ?? string.Empty;
        var type = TextSanitizer.SanitizeSingleLine(comic.Type?.Name);
        var imageUrl = ExtractThumbnailUrl(comic.Thumbnail);
        var genres = comic.Genres?
            .Select(g => TextSanitizer.SanitizeSingleLine(g.Name))
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .ToList() ?? [];

        return Manga.Create(
            title: title,
            author: author,
            type: type,
            source: ProviderKey,
            genres: genres,
            description: description,
            imageUrl: imageUrl);
    }

    private static List<int> GenerateChapterViews(int totalViews, int chapterCount)
    {
        if (chapterCount <= 0) return [];
        if (totalViews <= 0) return Enumerable.Repeat(0, chapterCount).ToList();

        var rand = new Random();

        // Step 1: generate weight (awal lebih besar)
        var weights = new double[chapterCount];
        for (int i = 0; i < chapterCount; i++)
        {
            var baseWeight = chapterCount - i;
            weights[i] = baseWeight * (0.7 + rand.NextDouble() * 0.6);
        }

        var weightSum = weights.Sum();

        // Step 2: convert ke view
        var views = weights
            .Select(w => (int)Math.Floor(w / weightSum * totalViews))
            .ToList();

        // Step 3: fix rounding (biar total pas)
        var diff = totalViews - views.Sum();
        for (int i = 0; i < diff; i++)
        {
            views[rand.Next(chapterCount)]++;
        }

        return views;
    }

    protected override async Task<List<Chapter>> ExtractChaptersMetadata(CancellationToken ct = default)
    {
        var chapters = new List<Chapter>();
        if (string.IsNullOrWhiteSpace(_currentSlug)) return chapters;

        var apiUrl = $"{BaseUrl}/api/comics/{Uri.EscapeDataString(_currentSlug)}/chapters";
        var response = await GetFromJsonAsync<KomikuChaptersResponse>(apiUrl, ct);
        if (response?.Chapters == null || response.Chapters.Count == 0) return chapters;

        // Urutkan terbaru ke terlama agar konsisten dengan perilaku sebelumnya
        var ordered = response.Chapters.OrderByDescending(c => c.Number).ToList();
        var viewsGenerated = GenerateChapterViews(_currentTotalViews, ordered.Count);
        var viewIndex = ordered.Count - 1;

        foreach (var ch in ordered)
        {
            var numberStr = ch.Number.ToString(CultureInfo.InvariantCulture);
            var chapterSlug = !string.IsNullOrWhiteSpace(ch.Slug) ? ch.Slug : $"chapter-{numberStr}";
            var link = $"{BaseUrl}/{_currentSlug}-{chapterSlug}";
            var uploadDate = ch.PublishedAt.HasValue ? ch.PublishedAt.Value.UtcDateTime : DateTime.MinValue;

            var totalView = viewIndex >= 0 ? viewsGenerated[viewIndex] : 0;
            viewIndex--;

            chapters.Add(new Chapter(
                id: ChapterId.New(),
                number: ch.Number,
                link: link,
                chapterProvider: Provider.ProviderName,
                chapterProviderIcon: Provider.ProviderIcon,
                language: DefaultIndonesianLanguage,
                totalView: totalView,
                uploadDate: uploadDate));
        }

        return chapters;
    }

    public async Task<LatestFeedPage> FetchLatestUpdatesAsync(int page, CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var url = $"{BaseUrl}/api/comics?page={safePage}&sort=latest";
        var response = await GetFromJsonAsync<KomikuListResponse>(url, ct);
        return MapToLatestFeedPage(response, BaseUrl, safePage);
    }

    public static LatestFeedPage MapToLatestFeedPage(KomikuListResponse? response, string baseUrl, int page)
    {
        if (response?.Items == null || response.Items.Count == 0)
            return new LatestFeedPage([], false);

        var normalizedBaseUrl = baseUrl.TrimEnd('/');
        var items = new List<LatestFeedItem>(response.Items.Count);

        foreach (var entry in response.Items)
        {
            if (string.IsNullOrWhiteSpace(entry.Slug)) continue;

            items.Add(new LatestFeedItem(
                Slug: entry.Slug.Trim(),
                Title: TextSanitizer.SanitizeSingleLine(entry.Title),
                DetailUrl: $"{normalizedBaseUrl}/manga/{entry.Slug.Trim()}",
                LatestChapterNumber: entry.LatestChapter?.Number ?? 0,
                PublishedAt: entry.LatestChapter?.PublishedAt));
        }

        var hasMore = response.Total > 0 && response.PerPage > 0
            ? Math.Max(1, page) * response.PerPage < response.Total
            : response.Items.Count >= 24;

        return new LatestFeedPage(items, hasMore);
    }

    public override async Task<List<SearchItem>> SearchManga(SearchRequest request, CancellationToken ct)
    {
        string url;
        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            url = $"{BaseUrl}/api/search?q={HttpUtility.UrlEncode(request.Keyword)}";
        }
        else
        {
            var queryParams = new List<string>
            {
                $"page={Math.Max(1, request.Page)}",
                "sort=latest"
            };

            if (!string.IsNullOrWhiteSpace(request.Type))
                queryParams.Add($"tipe={HttpUtility.UrlEncode(request.Type.Trim().ToLowerInvariant())}");

            var genre = request.Genres?.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g));
            if (!string.IsNullOrWhiteSpace(genre))
                queryParams.Add($"genre={HttpUtility.UrlEncode(genre.Trim().ToLowerInvariant())}");

            if (!string.IsNullOrWhiteSpace(request.Status))
                queryParams.Add($"status={HttpUtility.UrlEncode(request.Status.Trim().ToLowerInvariant())}");

            url = $"{BaseUrl}/api/comics?{string.Join("&", queryParams)}";
        }

        var response = await GetFromJsonAsync<KomikuListResponse>(url, ct);
        var results = new List<SearchItem>();
        if (response?.Items == null) return results;

        foreach (var entry in response.Items)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.Slug)) continue;

                var item = new SearchItem
                {
                    Title = TextSanitizer.SanitizeSingleLine(entry.Title),
                    DetailUrl = $"{BaseUrl}/manga/{entry.Slug}",
                    Thumbnail = ExtractThumbnailUrl(entry.Thumbnail),
                    Type = TextSanitizer.SanitizeSingleLine(entry.Type?.Name),
                    Genre = entry.Genres != null
                        ? string.Join(", ", entry.Genres.Select(g => TextSanitizer.SanitizeSingleLine(g.Name)).Where(n => !string.IsNullOrWhiteSpace(n)))
                        : string.Empty,
                    LatestChapterNumber = entry.LatestChapter?.Number ?? 0,
                    LastUpdateText = entry.LatestChapter?.PublishedAt?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty
                };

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

    public static string ResolveImageUrl(string src, string? onError = null)
    {
        if (string.IsNullOrWhiteSpace(src)) return string.Empty;

        var transformed = src.Trim();
        if (transformed.StartsWith("//", StringComparison.OrdinalIgnoreCase))
        {
            transformed = "https:" + transformed;
        }

        if (!string.IsNullOrWhiteSpace(onError))
        {
            var replaceMatch = Regex.Match(onError, @"replace\(\s*['""]([^'""]+)['""]\s*,\s*['""]([^'""]+)['""]\s*\)");
            if (replaceMatch.Success)
            {
                var oldVal = replaceMatch.Groups[1].Value;
                var newVal = replaceMatch.Groups[2].Value;
                transformed = transformed.Replace(oldVal, newVal);
            }
        }

        // Komiku images on dead image*.komiku.to subdomains should fallback to img.komiku.org
        transformed = Regex.Replace(transformed, @"image\d+\.komiku\.to", "img.komiku.org", RegexOptions.IgnoreCase);
        return transformed;
    }

    public static bool IsChapterImage(string src)
    {
        if (string.IsNullOrWhiteSpace(src)) return false;
        return !src.Contains("promosi", StringComparison.OrdinalIgnoreCase) &&
               !src.Contains("banner", StringComparison.OrdinalIgnoreCase) &&
               !src.Contains("iklan", StringComparison.OrdinalIgnoreCase);
    }

    public static string ExtractImageSrc(HtmlNode imgNode)
    {
        var src = imgNode.GetAttributeValue("data-src", string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            src = imgNode.GetAttributeValue("data-lazy-src", string.Empty).Trim();
        }
        if (string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            src = imgNode.GetAttributeValue("data-original", string.Empty).Trim();
        }
        if (string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            src = imgNode.GetAttributeValue("src", string.Empty).Trim();
        }

        return src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? string.Empty : src;
    }

    private async Task<List<(string OriginalUrl, string TransformedUrl)>> FetchChapterImageUrlsAsync(
        Chapter chapter,
        string fullUrl,
        CancellationToken ct)
    {
        var chapterImages = new List<(string OriginalUrl, string TransformedUrl)>();

        // 1. Coba endpoint JSON API baru: /api/comics/{slug}/chapters/{number}/pages
        var (mangaSlug, chapterNumber) = ExtractChapterRef(fullUrl, chapter.Number);
        if (!string.IsNullOrWhiteSpace(mangaSlug) && !string.IsNullOrWhiteSpace(chapterNumber))
        {
            try
            {
                var pagesApiUrl = $"{BaseUrl}/api/comics/{Uri.EscapeDataString(mangaSlug)}/chapters/{Uri.EscapeDataString(chapterNumber)}/pages";
                var pagesResponse = await GetFromJsonAsync<KomikuChapterPagesResponse>(pagesApiUrl, ct);
                if (pagesResponse?.Pages != null && pagesResponse.Pages.Count > 0)
                {
                    foreach (var page in pagesResponse.Pages.OrderBy(p => p.PageNumber).ThenBy(p => p.Part))
                    {
                        var src = page.Src?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(src)) continue;

                        if (src.StartsWith("//", StringComparison.OrdinalIgnoreCase))
                            src = "https:" + src;
                        else if (src.StartsWith("/", StringComparison.OrdinalIgnoreCase))
                            src = BaseUrl + src;

                        if (!IsChapterImage(src)) continue;

                        var transformed = ResolveImageUrl(src);
                        chapterImages.Add((src, transformed));
                    }

                    if (chapterImages.Count > 0) return chapterImages;
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to fetch chapter pages via JSON API for {Url}. Falling back to HTML scraping.", fullUrl);
            }
        }

        // 2. Fallback ke SSR HTML reader SvelteKit (<div data-reader=""><section data-chapter="...">...<img src="..."></section></div>)
        var chapterDoc = await GetHtml(fullUrl, ct: ct);
        var selector = !string.IsNullOrWhiteSpace(Provider.PageSelectors.Images)
            ? Provider.PageSelectors.Images
            : "//div[@data-reader]//img";

        var imageNodes = chapterDoc.DocumentNode.SelectNodes(selector)
            ?? chapterDoc.DocumentNode.SelectNodes("//section[@data-chapter]//img")
            ?? chapterDoc.DocumentNode.SelectNodes("//div[@id='Baca_Komik']//img");

        if (imageNodes == null) return chapterImages;

        foreach (var imgNode in imageNodes)
        {
            var src = ExtractImageSrc(imgNode);
            if (string.IsNullOrWhiteSpace(src)) continue;

            if (src.StartsWith("//", StringComparison.OrdinalIgnoreCase))
                src = "https:" + src;
            else if (src.StartsWith("/", StringComparison.OrdinalIgnoreCase))
                src = BaseUrl + src;

            if (!IsChapterImage(src)) continue;

            var onError = imgNode.GetAttributeValue("onerror", string.Empty);
            var transformed = ResolveImageUrl(src, onError);
            chapterImages.Add((src, transformed));
        }

        return chapterImages;
    }

    public override async Task<Chapter> GetChapterPage(
        string mangaTitle,
        Chapter chapter,
        CancellationToken ct = default,
        Func<int, int, Task>? onProgress = null)
    {
        var url = chapter.Link;
        if (string.IsNullOrWhiteSpace(url)) return chapter;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            url = BaseUrl + "/" + url.TrimStart('/');

        var chapterImages = await FetchChapterImageUrlsAsync(chapter, url, ct);
        if (chapterImages.Count == 0) return chapter;

        var total = chapterImages.Count;
        var completed = 0;
        if (onProgress != null && total > 0)
        {
            await onProgress(0, total);
        }

        var downloadTasks = chapterImages.Select(async (imgInfo, index) =>
        {
            var primaryUrl = imgInfo.TransformedUrl;
            var fallbackUrl = imgInfo.OriginalUrl;

            await Semaphore.WaitAsync(ct);
            try
            {
                var result = await DownloadAndConvertToWebP(
                    mangaTitle,
                    chapter.Number.ToString(CultureInfo.InvariantCulture),
                    primaryUrl,
                    index + 1,
                    ct);

                // If primary download failed and produced a fallback broken image, try original URL if different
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
                Logger.LogError(ex, "Failed to download/convert image at index {Index} for {MangaTitle} (Komiku)", index, mangaTitle);
                throw;
            }
            finally
            {
                Semaphore.Release();
            }
        });

        var results = await Task.WhenAll(downloadTasks);
        chapter.AddPages(results.OrderBy(r => r.Index).Where(r => r.Page != null).Select(r => r.Page!).ToList());
        return chapter;
    }

    // DTOs untuk JSON API komiku.to
    public sealed class KomikuComicDetailResponse
    {
        [JsonPropertyName("comic")]
        public KomikuComicItem? Comic { get; set; }
    }

    public sealed class KomikuListResponse
    {
        [JsonPropertyName("items")]
        public List<KomikuComicItem> Items { get; set; } = [];

        [JsonPropertyName("page")]
        public int Page { get; set; }

        [JsonPropertyName("per_page")]
        public int PerPage { get; set; }

        [JsonPropertyName("total")]
        public int Total { get; set; }
    }

    public sealed class KomikuComicItem
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("slug")]
        public string Slug { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("thumbnail")]
        public KomikuThumbnail? Thumbnail { get; set; }

        [JsonPropertyName("status")]
        public KomikuTerm? Status { get; set; }

        [JsonPropertyName("type")]
        public KomikuTerm? Type { get; set; }

        [JsonPropertyName("genres")]
        public List<KomikuTerm>? Genres { get; set; }

        [JsonPropertyName("latest_chapter")]
        public KomikuChapterSummary? LatestChapter { get; set; }

        [JsonPropertyName("stats")]
        public KomikuStats? Stats { get; set; }

        [JsonPropertyName("synopsis")]
        public string? Synopsis { get; set; }

        [JsonPropertyName("summary")]
        public string? Summary { get; set; }

        [JsonPropertyName("about")]
        public JsonElement? About { get; set; }

        [JsonPropertyName("creator")]
        public JsonElement? Creator { get; set; }
    }

    public sealed class KomikuThumbnail
    {
        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }

        [JsonPropertyName("variants")]
        public Dictionary<string, string>? Variants { get; set; }
    }

    public sealed class KomikuTerm
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("slug")]
        public string Slug { get; set; } = string.Empty;
    }

    public sealed class KomikuStats
    {
        [JsonPropertyName("views_total")]
        public int ViewsTotal { get; set; }
    }

    public sealed class KomikuChaptersResponse
    {
        [JsonPropertyName("chapters")]
        public List<KomikuChapterSummary> Chapters { get; set; } = [];

        [JsonPropertyName("total")]
        public int Total { get; set; }
    }

    public sealed class KomikuChapterSummary
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("number")]
        public double Number { get; set; }

        [JsonPropertyName("slug")]
        public string Slug { get; set; } = string.Empty;

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("is_premium")]
        public bool IsPremium { get; set; }

        [JsonPropertyName("page_count")]
        public int PageCount { get; set; }
    }

    public sealed class KomikuChapterPagesResponse
    {
        [JsonPropertyName("chapter_id")]
        public int ChapterId { get; set; }

        [JsonPropertyName("is_premium")]
        public bool IsPremium { get; set; }

        [JsonPropertyName("pages")]
        public List<KomikuChapterPageItem> Pages { get; set; } = [];
    }

    public sealed class KomikuChapterPageItem
    {
        [JsonPropertyName("page_number")]
        public int PageNumber { get; set; }

        [JsonPropertyName("part")]
        public int Part { get; set; }

        [JsonPropertyName("width")]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        public int Height { get; set; }

        [JsonPropertyName("src")]
        public string Src { get; set; } = string.Empty;
    }
}
