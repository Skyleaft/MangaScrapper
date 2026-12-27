using System.Text.Json;
using HtmlAgilityPack;
using MangaScrapper.Core.BackgroundJobs;
using MangaScrapper.Core.Scrapers;
using MangaScrapper.Core.Scrapers.Komiku;
using Xunit;

namespace UnitTests.MangaScrapper;

public class KomikuParsingTests
{
    [Theory]
    [InlineData("https://image2.komiku.to/komiku-promosi.webp", false)]
    [InlineData("https://komiku.org/assets/banner-iklan.jpg", false)]
    [InlineData("https://image2.komiku.to/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/1.webp", true)]
    [InlineData("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/7.webp", true)]
    [InlineData("https://image2.komiku.to/uploads2/2793755-1.jpg", true)]
    public void IsChapterImage_ShouldFilterPromotionsAndAds(string url, bool expected)
    {
        var result = KomikuService.IsChapterImage(url);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ResolveImageUrl_ShouldReplaceFromOnErrorAttribute()
    {
        var src = "https://image3.komiku.to/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/7.webp";
        var onError = "if(!this.dataset.f){this.dataset.f=1;this.src=this.src.replace('image3.komiku.to','img.komiku.org')}";

        var resolved = KomikuService.ResolveImageUrl(src, onError);

        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/7.webp", resolved);
    }

    [Fact]
    public void ResolveImageUrl_ShouldFallbackReplaceDeadImageToDomains()
    {
        var src = "https://image4.komiku.to/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/12.webp";

        var resolved = KomikuService.ResolveImageUrl(src, null);

        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/12.webp", resolved);
    }

    [Fact]
    public void ResolveImageUrl_ShouldKeepAlreadyCorrectImgKomikuOrg()
    {
        var src = "https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/67.webp";

        var resolved = KomikuService.ResolveImageUrl(src, null);

        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/67.webp", resolved);
    }

    [Fact]
    public void ReaderHtml_ShouldExtractOnlyChapterPagesAndResolveOnerror()
    {
        var html = """
        <div id="Baca_Komik" onclick="klik('body')">
        <h2 class="judulbaca">Baca Online</h2>
        <div class="iklan mobile"></div>
        <img src="https://image2.komiku.to/komiku-promosi.webp">
        <img src="https://image2.komiku.to/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/1.webp" alt="Komik The Extra’s Academy Survival Guide Chapter 124 gambar 1" class="klazy ww" id="1" onerror="if(!this.dataset.f){this.dataset.f=1;this.src=this.src.replace('image2.komiku.to','img.komiku.org')}">
        <img src="https://image3.komiku.to/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/7.webp" alt="The Extra’s Academy Survival Guide Chapter 124 Gambar 7" class="ww" id="7" onerror="if(!this.dataset.f){this.dataset.f=1;this.src=this.src.replace('image3.komiku.to','img.komiku.org')}" data-f="1">
        <img src="https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/67.webp" alt="The Extra’s Academy Survival Guide Chapter 124 Gambar 67" class="ww" id="67">
        <div class="iklan mobile"></div>
        </div>
        """;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var imageNodes = doc.DocumentNode.SelectNodes("//div[@id='Baca_Komik']//img[@src]");
        Assert.NotNull(imageNodes);

        var chapterImages = new List<string>();
        foreach (var imgNode in imageNodes)
        {
            var src = imgNode.GetAttributeValue("src", string.Empty).Trim();
            if (!KomikuService.IsChapterImage(src)) continue;

            var onError = imgNode.GetAttributeValue("onerror", string.Empty);
            var resolved = KomikuService.ResolveImageUrl(src, onError);
            chapterImages.Add(resolved);
        }

        Assert.Equal(3, chapterImages.Count);
        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/1.webp", chapterImages[0]);
        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/7.webp", chapterImages[1]);
        Assert.Equal("https://img.komiku.org/upload5/the-extra-s-academy-survival-guide/124/2026-09-18/67.webp", chapterImages[2]);
    }

    [Theory]
    [InlineData("<img data-src=\"https://img.komiku.org/upload5/overgeared-new/348/1.webp\" class=\"klazy ww\">", "https://img.komiku.org/upload5/overgeared-new/348/1.webp")]
    [InlineData("<img src=\"https://img.komiku.org/upload5/overgeared-new/348/2.webp\" class=\"ww\">", "https://img.komiku.org/upload5/overgeared-new/348/2.webp")]
    [InlineData("<img src=\"data:image/svg+xml;base64,...\" data-src=\"https://img.komiku.org/upload5/overgeared-new/348/3.webp\">", "https://img.komiku.org/upload5/overgeared-new/348/3.webp")]
    [InlineData("<img data-lazy-src=\"https://img.komiku.org/upload5/overgeared-new/348/4.webp\">", "https://img.komiku.org/upload5/overgeared-new/348/4.webp")]
    [InlineData("<img src=\"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\">", "")]
    public void ExtractImageSrc_ShouldExtractFromDataSrcOrFallback(string imgHtml, string expected)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(imgHtml);
        var imgNode = doc.DocumentNode.SelectSingleNode("//img");
        Assert.NotNull(imgNode);

        var extracted = KomikuService.ExtractImageSrc(imgNode);
        Assert.Equal(expected, extracted);
    }

    [Fact]
    public void ReaderHtml_ShouldExtractPagesWithDataSrcAttributes()
    {
        var html = """
        <div id="Baca_Komik" onclick="klik('body')">
        <h2 class="judulbaca" style="text-align:center">Baca Online</h2>
        <div class="srv-pilih" role="group" aria-label="Pilih server gambar">
        <p>Loading Gambar Lambat? Ganti Server Gambar:</p><br>
        <div>
        <button type="button" data-srv="origin">Utama</button>
        </div>
        </div>
        <div class="iklan mobile"></div>
        <img data-src="https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/1.webp" alt="Komik Overgeared New Chapter 348 gambar 1" class="klazy ww" id="1" loading="lazy" decoding="async">
        <img data-src="https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/2_part1.webp" alt="Manhwa Overgeared New Chapter 348 gambar 2" class="klazy ww" id="2" loading="lazy" decoding="async">
        <img data-src="https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/2_part2.webp" alt="Overgeared New Chapter 348 Gambar 3" class="klazy ww" id="3" loading="lazy" decoding="async">
        <div class="iklan mobile"></div>
        </div>
        """;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var imageNodes = doc.DocumentNode.SelectNodes("//div[@id='Baca_Komik']//img");
        Assert.NotNull(imageNodes);

        var chapterImages = new List<string>();
        foreach (var imgNode in imageNodes)
        {
            var src = KomikuService.ExtractImageSrc(imgNode);
            if (!KomikuService.IsChapterImage(src)) continue;

            var onError = imgNode.GetAttributeValue("onerror", string.Empty);
            var resolved = KomikuService.ResolveImageUrl(src, onError);
            chapterImages.Add(resolved);
        }

        Assert.Equal(3, chapterImages.Count);
        Assert.Equal("https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/1.webp", chapterImages[0]);
        Assert.Equal("https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/2_part1.webp", chapterImages[1]);
        Assert.Equal("https://img.komiku.org/upload5/overgeared-new/348/2026-11-13/2_part2.webp", chapterImages[2]);
    }

    [Theory]
    [InlineData("https://komiku.to/manga/overgeared-new", "overgeared-new")]
    [InlineData("https://komiku.to/manga/one-piece/", "one-piece")]
    [InlineData("https://komiku.to/manga/overgeared-new?tab=chapters", "overgeared-new")]
    [InlineData("https://komiku.to/komik/overgeared-new/", "overgeared-new")]
    [InlineData("/manga/black-clover", "black-clover")]
    [InlineData("solo-leveling", "solo-leveling")]
    public void ExtractMangaSlug_ShouldParseNewAndLegacyUrls(string url, string expected)
    {
        var slug = KomikuService.ExtractMangaSlug(url);
        Assert.Equal(expected, slug);
    }

    [Theory]
    [InlineData("https://komiku.to/overgeared-new-chapter-353", "overgeared-new", "353")]
    [InlineData("https://komiku.to/overgeared-new-chapter-0.1", "overgeared-new", "0.1")]
    [InlineData("/one-piece-chapter-1203", "one-piece", "1203")]
    [InlineData("https://komiku.to/manga/one-piece/chapter-1203", "one-piece", "1203")]
    public void ExtractChapterRef_ShouldParseFlatAndNestedChapterUrls(string url, string expectedSlug, string expectedNumber)
    {
        var (slug, number) = KomikuService.ExtractChapterRef(url);
        Assert.Equal(expectedSlug, slug);
        Assert.Equal(expectedNumber, number);
    }

    [Fact]
    public void ExtractThumbnailUrl_ShouldReturnFirstVariantWithoutQueryString()
    {
        var thumbnail = new KomikuService.KomikuThumbnail
        {
            Width = 596,
            Height = 806,
            Variants = new Dictionary<string, string>
            {
                ["w596"] = "https://image.komiku.to/pub/overgeared-new/cover/01M9SB5S7QPF61S1X5JQ3CKCKN/cover.webp?v=123"
            }
        };

        var result = KomikuService.ExtractThumbnailUrl(thumbnail);
        Assert.Equal("https://image.komiku.to/pub/overgeared-new/cover/01M9SB5S7QPF61S1X5JQ3CKCKN/cover.webp", result);
    }

    [Fact]
    public void SvelteKitReaderHtml_ShouldExtractChapterImages()
    {
        var html = """
        <div class="mx-auto w-full pb-20" data-reader="" style="max-width: 800px;">
          <section data-chapter="419378" data-number="353" data-slug="chapter-353" class="w-full">
            <div class="relative w-full bg-muted" data-page="1">
              <picture>
                <img src="https://img.mangaku.top/upload5/overgeared-new/353/2026-12-19/1.webp" alt="Komik Overgeared New Chapter 353 gambar 1" referrerpolicy="no-referrer" />
              </picture>
            </div>
            <div class="relative w-full bg-muted" data-page="2">
              <picture>
                <img src="https://img.mangaku.top/upload5/overgeared-new/353/2026-12-19/2_part1.webp" alt="Komik Overgeared New Chapter 353 gambar 2" referrerpolicy="no-referrer" />
              </picture>
            </div>
          </section>
        </div>
        """;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var imageNodes = doc.DocumentNode.SelectNodes("//div[@data-reader]//img");
        Assert.NotNull(imageNodes);
        Assert.Equal(2, imageNodes.Count);
        Assert.Equal("https://img.mangaku.top/upload5/overgeared-new/353/2026-12-19/1.webp", KomikuService.ExtractImageSrc(imageNodes[0]));
        Assert.Equal("https://img.mangaku.top/upload5/overgeared-new/353/2026-12-19/2_part1.webp", KomikuService.ExtractImageSrc(imageNodes[1]));
    }

    [Fact]
    public void ComicDetailResponse_ShouldDeserializeWhenAboutIsRichTextObject()
    {
        var json = """
        {
          "comic": {
            "id": 7225,
            "slug": "the-yellow-haired-villain-in-female-main-characters-novel-wants-happiness",
            "title": "The Yellow-haired Villain",
            "synopsis": null,
            "summary": null,
            "about": {
              "type": "doc",
              "content": [
                {
                  "type": "paragraph",
                  "content": [
                    { "type": "text", "text": "Paragraf pertama." }
                  ]
                },
                {
                  "type": "paragraph",
                  "content": [
                    { "type": "text", "text": "Paragraf " },
                    { "type": "text", "text": "kedua." }
                  ]
                }
              ]
            }
          }
        }
        """;

        var response = JsonSerializer.Deserialize<KomikuService.KomikuComicDetailResponse>(json);

        Assert.NotNull(response?.Comic);
        Assert.Equal("Paragraf pertama.\n\nParagraf kedua.", KomikuService.ExtractRichText(response.Comic.About));
    }

    [Theory]
    [InlineData("null", "")]
    [InlineData("\"Deskripsi singkat\"", "Deskripsi singkat")]
    public void ComicDetailResponse_ShouldDeserializeWhenAboutIsNullOrString(string aboutJson, string expected)
    {
        var json = $$"""
        {
          "comic": {
            "id": 8131,
            "slug": "gwichonri",
            "title": "Gwichonri",
            "about": {{aboutJson}}
          }
        }
        """;

        var response = JsonSerializer.Deserialize<KomikuService.KomikuComicDetailResponse>(json);

        Assert.NotNull(response?.Comic);
        Assert.Equal(expected, KomikuService.ExtractRichText(response.Comic.About));
    }

    [Fact]
    public void MapToLatestFeedPage_ShouldMapItemsAndCalculateHasMore()
    {
        var publishedAt = new DateTimeOffset(2026, 12, 27, 13, 45, 40, TimeSpan.Zero);
        var response = new KomikuService.KomikuListResponse
        {
            Page = 1,
            PerPage = 24,
            Total = 100,
            Items =
            [
                new KomikuService.KomikuComicItem
                {
                    Slug = "gwichonri",
                    Title = "Gwichonri",
                    LatestChapter = new KomikuService.KomikuChapterSummary
                    {
                        Number = 122,
                        PublishedAt = publishedAt
                    }
                },
                new KomikuService.KomikuComicItem
                {
                    Slug = "",
                    Title = "Invalid"
                }
            ]
        };

        var result = KomikuService.MapToLatestFeedPage(response, "https://komiku.to/", 1);

        Assert.True(result.HasMore);
        Assert.Single(result.Items);
        Assert.Equal("gwichonri", result.Items[0].Slug);
        Assert.Equal("https://komiku.to/manga/gwichonri", result.Items[0].DetailUrl);
        Assert.Equal(122, result.Items[0].LatestChapterNumber);
        Assert.Equal(publishedAt, result.Items[0].PublishedAt);
    }

    [Fact]
    public void FilterPageByWatermark_ShouldStopEarlyAtWatermarkAndTrackMaxDate()
    {
        var t1 = new DateTimeOffset(2026, 12, 27, 14, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
        var watermark = new DateTime(2026, 12, 27, 13, 30, 0, DateTimeKind.Utc);

        var items = new List<LatestFeedItem>
        {
            new("new-comic", "New Comic", "https://komiku.to/manga/new-comic", 10, t1),
            new("already-seen", "Already Seen", "https://komiku.to/manga/already-seen", 5, t2),
            new("older-comic", "Older Comic", "https://komiku.to/manga/older-comic", 3, t3)
        };

        var (newItems, reachedWatermark, maxPublishedAtUtc) = LatestChapterWatcherLogic.FilterPageByWatermark(items, watermark);

        Assert.True(reachedWatermark);
        Assert.Single(newItems);
        Assert.Equal("new-comic", newItems[0].Slug);
        Assert.Equal(t1.UtcDateTime, maxPublishedAtUtc);
    }

    [Fact]
    public void FindMatchesToEnqueue_ShouldMatchBySlugOrTitleSkipOutdatedAndDeduplicate()
    {
        var idBySlug = Guid.NewGuid();
        var idByTitle = Guid.NewGuid();
        var idUpToDate = Guid.NewGuid();

        var library = new List<LibraryMangaIndexEntry>
        {
            new(idBySlug, "Overgeared", "https://komiku.to/manga/overgeared-new/", 352),
            new(idByTitle, "Solo Leveling", null, 199),
            new(idUpToDate, "Gwichonri", "https://komiku.to/manga/gwichonri", 122)
        };

        var feed = new List<LatestFeedItem>
        {
            new("overgeared-new", "Overgeared New", "https://komiku.to/manga/overgeared-new", 353, DateTimeOffset.UtcNow),
            new("overgeared-new", "Overgeared New", "https://komiku.to/manga/overgeared-new", 353, DateTimeOffset.UtcNow),
            new("solo-leveling-id", "  solo   leveling ", "https://komiku.to/manga/solo-leveling-id", 200, DateTimeOffset.UtcNow),
            new("gwichonri", "Gwichonri", "https://komiku.to/manga/gwichonri", 122, DateTimeOffset.UtcNow),
            new("not-in-library", "Random Manga", "https://komiku.to/manga/not-in-library", 10, DateTimeOffset.UtcNow)
        };

        var matches = LatestChapterWatcherLogic.FindMatchesToEnqueue(feed, library);

        Assert.Equal(2, matches.Count);
        Assert.Equal(idBySlug.ToString(), matches[0].MangaId);
        Assert.Equal(353, matches[0].LatestChapterNumber);
        Assert.Equal(idByTitle.ToString(), matches[1].MangaId);
        Assert.Equal(200, matches[1].LatestChapterNumber);
    }
}
