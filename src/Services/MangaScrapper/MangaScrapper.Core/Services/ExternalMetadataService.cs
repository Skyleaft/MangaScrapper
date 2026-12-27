using MangaScrapper.Core.Aggregates;
using MangaScrapper.Core.Common.Abstractions;
using NovaStack.Contracts.Responses;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;

namespace MangaScrapper.Core.Services;

public sealed class ExternalMetadataService : IExternalMetadataService
{
    private readonly HttpClient _httpClient;

    public ExternalMetadataService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// Searches metadata in priority order: MangaBaka (aggregates AniList, MAL, Kitsu, MangaUpdates, etc.)
    /// -> AniList -> MangaUpdates.
    /// </summary>
    public async Task<List<Manga>> SearchMetadataAsync(
        string title,
        int? mangaBakaId = null,
        int? anilistId = null,
        CancellationToken ct = default)
    {
        var mangaBakaResults = await SearchMangaBakaAsync(title, mangaBakaId, ct);
        if (mangaBakaResults.Count > 0)
            return mangaBakaResults;

        var anilistResults = await SearchAnilistAsync(title, anilistId, ct);
        if (anilistResults.Count > 0)
            return anilistResults;

        return await SearchMangaUpdatesAsync(title, null, ct);
    }

    public async Task<List<Manga>> SearchMangaBakaAsync(string title, int? mangaBakaId = null, CancellationToken ct = default)
    {
        try
        {
            if (mangaBakaId.HasValue && mangaBakaId.Value > 0)
            {
                var single = await _httpClient.GetFromJsonAsync<MangaBakaSingleResponse>(
                    $"https://api.mangabaka.org/v1/series/{mangaBakaId.Value}", ct);
                if (single?.Data != null)
                {
                    return [MapMangaBakaSeries(single.Data)];
                }
            }

            if (string.IsNullOrWhiteSpace(title))
                return [];

            var query = HttpUtility.ParseQueryString(string.Empty);
            query["q"] = title;
            query["limit"] = "10";

            var response = await _httpClient.GetFromJsonAsync<MangaBakaSearchResponse>(
                $"https://api.mangabaka.org/v1/series/search?{query}", ct);

            var items = response?.Data ?? [];
            return items
                .Where(item => !string.IsNullOrWhiteSpace(item.Title) || !string.IsNullOrWhiteSpace(item.RomanizedTitle))
                .Select(MapMangaBakaSeries)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static Manga MapMangaBakaSeries(MangaBakaSeriesItem item)
    {
        var title = !string.IsNullOrWhiteSpace(item.Title)
            ? item.Title
            : item.RomanizedTitle ?? item.NativeTitle ?? "Unknown";

        var author = item.Authors?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))
                     ?? item.Artists?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))
                     ?? "Unknown";

        var type = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(item.Type ?? "Unknown");

        var status = item.Status?.ToLowerInvariant() switch
        {
            "releasing" => "Ongoing",
            "completed" => "Completed",
            "hiatus" => "On Hiatus",
            "cancelled" or "canceled" => "Discontinued",
            "upcoming" => "Upcoming",
            _ => string.IsNullOrWhiteSpace(item.Status) ? "Unknown" : item.Status
        };

        DateTime? releaseDate = null;
        if (!string.IsNullOrWhiteSpace(item.Published?.StartDate) &&
            DateTime.TryParse(item.Published.StartDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedStart))
        {
            releaseDate = parsedStart.ToUniversalTime();
        }
        else if (item.Year.HasValue && item.Year.Value > 0)
        {
            releaseDate = new DateTime(item.Year.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        var synonyms = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.RomanizedTitle)) synonyms.Add(item.RomanizedTitle);
        if (!string.IsNullOrWhiteSpace(item.NativeTitle)) synonyms.Add(item.NativeTitle);
        if (item.SecondaryTitles != null)
        {
            foreach (var list in item.SecondaryTitles.Values)
            {
                if (list == null) continue;
                foreach (var entry in list)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Title))
                        synonyms.Add(entry.Title);
                }
            }
        }
        synonyms = synonyms
            .Where(s => !string.Equals(s, title, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var externalProviders = new List<ExternalProviderMetadata>();
        int malId = 0;
        int? anilistId = null;

        if (item.Source != null)
        {
            foreach (var (providerKey, sourceInfo) in item.Source)
            {
                if (sourceInfo == null) continue;

                var externalId = ExtractJsonId(sourceInfo.Id);
                var normalizedRating = sourceInfo.RatingNormalized.HasValue && sourceInfo.RatingNormalized.Value > 0
                    ? Math.Round(sourceInfo.RatingNormalized.Value / 10.0, 2)
                    : (double?)null;

                if (string.IsNullOrWhiteSpace(externalId) && !sourceInfo.Rating.HasValue && !normalizedRating.HasValue)
                    continue;

                var normalizedKey = providerKey.Trim().ToLowerInvariant();
                externalProviders.Add(new ExternalProviderMetadata(
                    Provider: normalizedKey,
                    ExternalId: externalId,
                    Rating: sourceInfo.Rating,
                    NormalizedRating: normalizedRating));

                if (normalizedKey == "my_anime_list" && int.TryParse(externalId, out var parsedMalId) && parsedMalId > 0)
                    malId = parsedMalId;
                else if (normalizedKey == "anilist" && int.TryParse(externalId, out var parsedAnilistId) && parsedAnilistId > 0)
                    anilistId = parsedAnilistId;
            }
        }

        // Also record MangaBaka itself when it has an id
        if (item.Id > 0)
        {
            var mbNormalized = item.Rating.HasValue && item.Rating.Value > 0
                ? Math.Round(item.Rating.Value / 10.0, 2)
                : (double?)null;

            externalProviders.Insert(0, new ExternalProviderMetadata(
                Provider: "mangabaka",
                ExternalId: item.Id.ToString(CultureInfo.InvariantCulture),
                Rating: item.Rating,
                NormalizedRating: mbNormalized));
        }

        var providerRatings = externalProviders
            .Where(p => !string.Equals(p.Provider, "mangabaka", StringComparison.OrdinalIgnoreCase) &&
                        p.NormalizedRating.HasValue && p.NormalizedRating.Value > 0)
            .Select(p => p.NormalizedRating!.Value)
            .ToList();

        double? averageRating = providerRatings.Count > 0
            ? Math.Round(providerRatings.Average(), 2)
            : (item.Rating.HasValue && item.Rating.Value > 0 ? Math.Round(item.Rating.Value / 10.0, 2) : null);

        var imageUrl = item.Cover?.X350?.X2
                       ?? item.Cover?.X350?.X1
                       ?? item.Cover?.Raw?.Url;

        var isNsfw = string.Equals(item.ContentRating, "erotica", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(item.ContentRating, "pornographic", StringComparison.OrdinalIgnoreCase);

        var genres = item.Genres?.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        var categories = item.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

        var manga = Manga.Create(
            title: title,
            author: author,
            type: type,
            source: "MangaBaka",
            malId: malId,
            anilistId: anilistId,
            mangaBakaId: item.Id > 0 ? item.Id : null,
            externalProviders: externalProviders,
            synonyms: synonyms,
            genres: genres,
            categories: categories,
            description: item.Description,
            imageUrl: imageUrl,
            url: item.CanonicalUrl,
            rating: averageRating,
            status: status,
            releaseDate: releaseDate,
            nsfw: isNsfw);

        manga.UpdateFromScrapper(
            malId: malId,
            rating: averageRating,
            popularity: item.Popularity?.Global?.Current ?? 0,
            members: 0,
            releaseDate: releaseDate,
            status: status,
            author: author);

        return manga;
    }

    private static string? ExtractJsonId(JsonElement? idElement)
    {
        if (idElement == null || idElement.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        return idElement.Value.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(idElement.Value.GetString()) ? null : idElement.Value.GetString()!.Trim(),
            JsonValueKind.Number => idElement.Value.GetRawText(),
            _ => null
        };
    }

    public async Task<List<Manga>> SearchAnilistAsync(string title, int? anilistId = null, CancellationToken ct = default)
    {
        var url = "https://graphql.anilist.co";
        object queryPayload = anilistId.HasValue
            ? new
            {
                query = @"
                    query ($id: Int) {
                        Page (page: 1, perPage: 10) {
                            media (id: $id, type: MANGA) {
                                id
                                idMal
                                title { romaji english native }
                                description
                                countryOfOrigin
                                format
                                status
                                chapters
                                volumes
                                coverImage { extraLarge large medium }
                                averageScore
                                popularity
                                favourites
                                genres
                                synonyms
                                tags { name rank }
                                startDate { year month day }
                                staff {
                                    edges {
                                        role
                                        node {
                                            name { full }
                                        }
                                    }
                                }
                            }
                        }
                    }",
                variables = new { id = anilistId.Value }
            }
            : new
            {
                query = @"
                    query ($search: String) {
                        Page (page: 1, perPage: 10) {
                            media (search: $search, type: MANGA) {
                                id
                                idMal
                                title { romaji english native }
                                description
                                countryOfOrigin
                                format
                                status
                                chapters
                                volumes
                                coverImage { extraLarge large medium }
                                averageScore
                                popularity
                                favourites
                                genres
                                synonyms
                                tags { name rank }
                                startDate { year month day }
                                staff {
                                    edges {
                                        role
                                        node {
                                            name { full }
                                        }
                                    }
                                }
                            }
                        }
                    }",
                variables = new { search = title }
            };

        try
        {
            var response = await _httpClient.PostAsJsonAsync(url, queryPayload, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<AnilistResponse>(cancellationToken: ct);
            var items = result?.Data?.Page?.Media ?? [];
            
            var mangaList = new List<Manga>();
            foreach (var item in items)
            {
                var titleToUse = (item.ComicType == ComicType.Manga
                    ? item.Title?.Romaji
                    : item.Title?.English ?? item.Title?.Romaji ?? item.Title?.Native) ?? "Unknown";
                
                var author = "Unknown";
                var staffEdges = item.Staff?.Edges;
                if (staffEdges != null && staffEdges.Any())
                {
                    var mainAuthor = staffEdges.FirstOrDefault(e => e.Role != null && (e.Role.Contains("Story") || e.Role.Contains("Art") || e.Role.Contains("Original Creator")));
                    if (mainAuthor != null && mainAuthor.Node?.Name?.Full != null)
                    {
                        author = mainAuthor.Node.Name.Full;
                    }
                    else if (staffEdges.First().Node?.Name?.Full != null)
                    {
                        author = staffEdges.First().Node!.Name!.Full!;
                    }
                }

                var synonyms = (item.Synonyms ?? [])
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var mangaEnglishTitleAlternative = item.ComicType == ComicType.Manga ? item.Title?.English : null;
                if (!string.IsNullOrWhiteSpace(mangaEnglishTitleAlternative) && !synonyms.Contains(mangaEnglishTitleAlternative, StringComparer.OrdinalIgnoreCase))
                {
                    synonyms.Add(mangaEnglishTitleAlternative);
                }

                var mediaWithCleanedSynonyms = item with { Synonyms = synonyms };

                var normalizedAnilistRating = item.AverageScore.HasValue ? item.AverageScore.Value / 10.0 : (double?)null;
                var anilistProviders = new List<ExternalProviderMetadata>
                {
                    new("anilist", item.Id.ToString(CultureInfo.InvariantCulture), normalizedAnilistRating, normalizedAnilistRating)
                };
                if (item.IdMal.HasValue && item.IdMal.Value > 0)
                {
                    anilistProviders.Add(new("my_anime_list", item.IdMal.Value.ToString(CultureInfo.InvariantCulture), null, null));
                }

                var manga = Manga.Create(
                    title: titleToUse,
                    author: author,
                    type: item.ComicType.ToString(),
                    source: "Anilist",
                    malId: item.IdMal ?? 0,
                    anilistId: item.Id,
                    synonyms: synonyms,
                    genres: item.Genres ?? [],
                    categories: item.Tags?.Select(t => t.Name).Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList() ?? [],
                    description: item.Description,
                    imageUrl: item.CoverImage?.Large ?? item.CoverImage?.Medium ?? item.CoverImage?.ExtraLarge,
                    rating: normalizedAnilistRating,
                    status: item.Status,
                    externalProviders: anilistProviders
                );
                manga.ReconstituteFromAnilist(mediaWithCleanedSynonyms);
                mangaList.Add(manga);
            }
            return mangaList;
        }
        catch
        {
            return [];
        }
    }

    public async Task<List<Manga>> SearchMangaUpdatesAsync(string title, int? mangaUpdateId = null, CancellationToken ct = default)
    {
        try
        {
            if (mangaUpdateId != null)
            {
                try
                {
                    var details = await _httpClient.GetFromJsonAsync<MangaUpdatesSeriesResponse>($"https://api.mangaupdates.com/v1/series/{mangaUpdateId}", ct);
                    if (details != null)
                    {
                        var author = details.Authors?.FirstOrDefault(a => a.Type == "Author")?.Name ?? details.Authors?.FirstOrDefault()?.Name ?? "Unknown";
                        var categories = details.Categories?.OrderByDescending(x => x.Votes).Select(c => c.Category).Where(c => !string.IsNullOrEmpty(c)).Cast<string>().ToList();
                        var genres = details.Genres?.Select(g => g.Genre).Where(g => !string.IsNullOrEmpty(g)).Cast<string>().ToList() ?? new List<string>();

                        DateTime? releaseDate = null;
                        if (!string.IsNullOrEmpty(details.Year) && int.TryParse(details.Year, out int year))
                        {
                            releaseDate = new DateTime(year, 1, 1);
                        }

                        var muProviders = new List<ExternalProviderMetadata>
                        {
                            new("manga_updates", (details.SeriesId ?? mangaUpdateId)?.ToString(CultureInfo.InvariantCulture), details.BayesianRating, details.BayesianRating)
                        };

                        var manga = Manga.Create(
                            title: details.Title ?? title,
                            author: author,
                            type: details.Type ?? "Unknown",
                            source: "MangaUpdates",
                            malId: 0,
                            anilistId: null,
                            mangaUpdateId: details.SeriesId ?? mangaUpdateId,
                            genres: genres,
                            categories: categories,
                            description: details.Description,
                            imageUrl: details.Image?.Url?.Original ?? details.Image?.Url?.Thumb,
                            rating: details.BayesianRating,
                            status: details.Completed ? "Completed" : "Ongoing",
                            releaseDate: releaseDate,
                            externalProviders: muProviders
                        );

                        return [manga];
                    }
                }
                catch
                {
                    // Fallback to title search if direct id lookup fails
                }
            }

            var query = new { search = title, perpage = 10 };
            var response = await _httpClient.PostAsJsonAsync("https://api.mangaupdates.com/v1/series/search", query, ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<MangaUpdatesSearchResponse>(cancellationToken: ct);
            var items = result?.Results?.Take(10).ToList() ?? [];

            var detailTasks = items.Where(i => i.Record?.SeriesId != null).Select(async item =>
            {
                var record = item.Record!;
                
                MangaUpdatesSeriesResponse? details = null;
                try
                {
                    details = await _httpClient.GetFromJsonAsync<MangaUpdatesSeriesResponse>($"https://api.mangaupdates.com/v1/series/{record.SeriesId}", ct);
                }
                catch
                {
                    // Ignore detail fetch errors
                }

                var author = details?.Authors?.FirstOrDefault(a => a.Type == "Author")?.Name ?? "Unknown";
                var categories = new List<string>();
                if (details.Categories.Count > 15 && details.Categories.Max(x=>x.Votes)>5)
                {
                    categories= details?.Categories?
                        .Where(x=>x.Votes>1)
                        .OrderByDescending(x=>x.Votes)
                        .Select(c => c.Category)
                        .Where(c => !string.IsNullOrEmpty(c))
                        .Cast<string>()
                        .ToList();
                }
                else
                {
                    categories= details?.Categories?
                        .OrderByDescending(x=>x.Votes)
                        .Select(c => c.Category)
                        .Where(c => !string.IsNullOrEmpty(c))
                        .Cast<string>()
                        .ToList();
                }
                 
                var genres = record.Genres?.Select(g => g.Genre).Where(g => !string.IsNullOrEmpty(g)).Cast<string>().ToList() ?? new List<string>();

                DateTime? releaseDate = null;
                if (!string.IsNullOrEmpty(record.Year) && int.TryParse(record.Year, out int year))
                {
                    releaseDate = new DateTime(year, 1, 1);
                }

                return Manga.Create(
                    title: record.Title ?? "Unknown",
                    author: author,
                    type: record.Type ?? "Unknown",
                    source: "MangaUpdates",
                    malId: 0,
                    anilistId: null,
                    mangaUpdateId:record.SeriesId,
                    genres: genres,
                    categories: categories,
                    description: record.Description,
                    imageUrl: record.Image?.Url?.Original ?? record.Image?.Url?.Thumb,
                    rating: record.BayesianRating,
                    status: details?.Completed == true ? "Completed" : "Ongoing",
                    releaseDate: releaseDate
                );
            });

            var mangaList = await Task.WhenAll(detailTasks);
            return mangaList.ToList();
        }
        catch
        {
            return new List<Manga>();
        }
    }

    // MangaBaka v1 API DTOs
    public sealed class MangaBakaSearchResponse
    {
        [JsonPropertyName("data")]
        public List<MangaBakaSeriesItem> Data { get; set; } = [];
    }

    public sealed class MangaBakaSingleResponse
    {
        [JsonPropertyName("data")]
        public MangaBakaSeriesItem? Data { get; set; }
    }

    public sealed class MangaBakaSeriesItem
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("canonical_url")]
        public string? CanonicalUrl { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("native_title")]
        public string? NativeTitle { get; set; }

        [JsonPropertyName("romanized_title")]
        public string? RomanizedTitle { get; set; }

        [JsonPropertyName("secondary_titles")]
        public Dictionary<string, List<MangaBakaSecondaryTitle>?>? SecondaryTitles { get; set; }

        [JsonPropertyName("cover")]
        public MangaBakaCover? Cover { get; set; }

        [JsonPropertyName("authors")]
        public List<string>? Authors { get; set; }

        [JsonPropertyName("artists")]
        public List<string>? Artists { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("year")]
        public int? Year { get; set; }

        [JsonPropertyName("published")]
        public MangaBakaPublished? Published { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("content_rating")]
        public string? ContentRating { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("popularity")]
        public MangaBakaPopularity? Popularity { get; set; }

        [JsonPropertyName("genres")]
        public List<string>? Genres { get; set; }

        [JsonPropertyName("tags")]
        public List<string>? Tags { get; set; }

        [JsonPropertyName("source")]
        public Dictionary<string, MangaBakaSourceItem?>? Source { get; set; }
    }

    public sealed class MangaBakaSecondaryTitle
    {
        [JsonPropertyName("title")]
        public string? Title { get; set; }
    }

    public sealed class MangaBakaCover
    {
        [JsonPropertyName("raw")]
        public MangaBakaCoverRaw? Raw { get; set; }

        [JsonPropertyName("x350")]
        public MangaBakaCoverVariant? X350 { get; set; }
    }

    public sealed class MangaBakaCoverRaw
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }

    public sealed class MangaBakaCoverVariant
    {
        [JsonPropertyName("x1")]
        public string? X1 { get; set; }

        [JsonPropertyName("x2")]
        public string? X2 { get; set; }
    }

    public sealed class MangaBakaPublished
    {
        [JsonPropertyName("start_date")]
        public string? StartDate { get; set; }
    }

    public sealed class MangaBakaPopularity
    {
        [JsonPropertyName("global")]
        public MangaBakaPopularityRank? Global { get; set; }
    }

    public sealed class MangaBakaPopularityRank
    {
        [JsonPropertyName("current")]
        public int Current { get; set; }
    }

    public sealed class MangaBakaSourceItem
    {
        [JsonPropertyName("id")]
        public JsonElement? Id { get; set; }

        [JsonPropertyName("rating")]
        public double? Rating { get; set; }

        [JsonPropertyName("rating_normalized")]
        public double? RatingNormalized { get; set; }
    }
}
