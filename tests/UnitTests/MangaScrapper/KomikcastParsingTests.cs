using HtmlAgilityPack;
using MangaScrapper.Core.Scrapers.Komikcast;
using Xunit;

namespace UnitTests.MangaScrapper;

public class KomikcastParsingTests
{
    [Theory]
    [InlineData("black-clover", "https://v2.komikcast.ac/index.php?comic=black-clover")]
    [InlineData("/index.php?comic=black-clover", "https://v2.komikcast.ac/index.php?comic=black-clover")]
    [InlineData("index.php?comic=black-clover", "https://v2.komikcast.ac/index.php?comic=black-clover")]
    [InlineData("https://v2.komikcast.ac/index.php?comic=black-clover", "https://v2.komikcast.ac/index.php?comic=black-clover")]
    public void NormalizeDetailUrl_ShouldResolveRelativeAndSlugUrls(string input, string expected)
    {
        var result = KomikcastService.NormalizeDetailUrl(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("/image.php?id=81357&amp;variant=cover", "https://v2.komikcast.ac/image.php?id=81357&variant=cover")]
    [InlineData("https://komikcast-media.sgp1.vultrobjects.com/a/b.webp", "https://komikcast-media.sgp1.vultrobjects.com/a/b.webp")]
    [InlineData("//img.komikcast.ac/1.webp", "https://img.komikcast.ac/1.webp")]
    public void ResolveAbsoluteUrl_ShouldDecodeAndPreserveQueryString(string input, string expected)
    {
        var result = KomikcastService.ResolveAbsoluteUrl(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("Berjalan", "Ongoing")]
    [InlineData("Tamat", "Completed")]
    [InlineData("Hiatus", "Hiatus")]
    [InlineData("Ongoing", "Ongoing")]
    public void NormalizeStatus_ShouldMapIndonesianAndEnglishStatuses(string input, string expected)
    {
        var result = KomikcastService.NormalizeStatus(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("19.1 rb", 19100)]
    [InlineData("1,5 jt", 1500000)]
    [InlineData("2.345", 2345)]
    [InlineData("420", 420)]
    [InlineData("", 0)]
    public void ParseViewCount_ShouldParseIndonesianUnits(string input, int expected)
    {
        var result = KomikcastService.ParseViewCount(input);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ExtractChapterImageUrls_ShouldSkipSponsorBannersAndNoscriptDuplicates()
    {
        var html = """
        <div class="sponsor-slot">
          <img src="/assets/sponsor-bm88-4f0b07d80e.webp" alt="Banner sponsor" />
        </div>
        <div class="reading-pages" role="group">
          <img hidden data-reader-src="/image.php?id=10651813&amp;proxy=1" data-source-src="https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0001.webp" data-proxy-src="/image.php?id=10651813&amp;proxy=1" alt="Halaman 1" />
          <noscript><img src="/image.php?id=10651813&amp;proxy=1" alt="Halaman 1" /></noscript>
          <img hidden data-reader-src="https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0002.webp" data-source-src="https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0002.webp" data-proxy-src="/image.php?id=10651814&amp;proxy=1" alt="Halaman 2" />
          <noscript><img src="https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0002.webp" alt="Halaman 2" /></noscript>
        </div>
        """;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var images = KomikcastService.ExtractChapterImageUrls(doc);

        Assert.Equal(2, images.Count);
        Assert.Equal("https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0001.webp", images[0].PrimaryUrl);
        Assert.Equal("https://v2.komikcast.ac/image.php?id=10651813&proxy=1", images[0].FallbackUrl);
        Assert.Equal("https://komikcast-media.sgp1.vultrobjects.com/chapter-0086.2/0002.webp", images[1].PrimaryUrl);
        Assert.Equal("https://v2.komikcast.ac/image.php?id=10651814&proxy=1", images[1].FallbackUrl);
    }
}
