using System.Text.Json;
using FluentAssertions;
using MangaScrapper.Core.Aggregates;
using MangaScrapper.Core.Services;
using Xunit;

namespace UnitTests.MangaScrapper;

public class ExternalMetadataTests
{
    [Fact]
    public void MapMangaBakaSeries_ShouldMapMultiProviderIdsAndAverageNormalizedRatings()
    {
        var json = """
        {
          "data": {
            "id": 833,
            "canonical_url": "https://mangabaka.org/manhwa/833/Overgeared",
            "title": "Overgeared",
            "native_title": "템빨",
            "romanized_title": "Tempal: Item no Chikara",
            "authors": ["Dong-Wook Lee", "Sae-Nal Park"],
            "type": "manhwa",
            "status": "releasing",
            "content_rating": "safe",
            "year": 2020,
            "published": { "start_date": "2020-04-01" },
            "rating": 78.6,
            "popularity": { "global": { "current": 147 } },
            "genres": ["Action", "Fantasy"],
            "tags": ["VRMMORPG", "MMORPG"],
            "source": {
              "anilist": { "id": 117460, "rating": 7.7, "rating_normalized": 77 },
              "anime_planet": { "id": "overgeared", "rating": 4.2, "rating_normalized": 84 },
              "anime_news_network": { "id": null, "rating": null, "rating_normalized": null },
              "kitsu": { "id": 56166, "rating": 8.008, "rating_normalized": 80 },
              "manga_updates": { "id": "9dvc1hr", "rating": 7.58, "rating_normalized": 76 },
              "my_anime_list": { "id": 147727, "rating": 7.72, "rating_normalized": 77 },
              "shikimori": { "id": 147727, "rating": 7.75, "rating_normalized": 78 }
            }
          }
        }
        """;

        var response = JsonSerializer.Deserialize<ExternalMetadataService.MangaBakaSingleResponse>(json);
        response?.Data.Should().NotBeNull();

        var manga = ExternalMetadataService.MapMangaBakaSeries(response!.Data!);

        manga.MangaBakaId.Should().Be(833);
        manga.AnilistId.Should().Be(117460);
        manga.MalId.Should().Be(147727);
        manga.Status.Should().Be("Ongoing");
        manga.Type.Should().Be("Manhwa");
        manga.Popularity.Should().Be(147);

        // Average of normalized ratings (excluding null anime_news_network and mangabaka aggregate):
        // (7.7 + 8.4 + 8.0 + 7.6 + 7.7 + 7.8) / 6 = 7.8666... -> 7.87
        manga.Rating.Should().Be(7.87);

        manga.ExternalProviders.Should().Contain(p => p.Provider == "mangabaka" && p.ExternalId == "833");
        manga.ExternalProviders.Should().Contain(p => p.Provider == "manga_updates" && p.ExternalId == "9dvc1hr" && p.NormalizedRating == 7.6);
        manga.ExternalProviders.Should().Contain(p => p.Provider == "anime_planet" && p.ExternalId == "overgeared" && p.Rating == 4.2 && p.NormalizedRating == 8.4);
        manga.ExternalProviders.Should().NotContain(p => p.Provider == "anime_news_network");
    }

    [Fact]
    public void UpsertProviderMetadata_ShouldRecalculateAverageRatingAndMirrorIds()
    {
        var manga = Manga.Create("Test Manga", "Author", "Manga", "Komiku");

        manga.UpsertProviderMetadata(new ExternalProviderMetadata("anilist", "100", 8.0, 8.0));
        manga.UpsertProviderMetadata(new ExternalProviderMetadata("my_anime_list", "200", 9.0, 9.0));
        manga.UpsertProviderMetadata(new ExternalProviderMetadata("kitsu", "300", null, null));

        manga.AnilistId.Should().Be(100);
        manga.MalId.Should().Be(200);
        manga.Rating.Should().Be(8.5);

        // Updating existing provider should replace, not duplicate
        manga.UpsertProviderMetadata(new ExternalProviderMetadata("anilist", "100", 7.0, 7.0));
        manga.ExternalProviders.Count(p => p.Provider == "anilist").Should().Be(1);
        manga.Rating.Should().Be(8.0);
    }

    [Fact]
    public void UpdateFromExternalMetadata_ShouldMergeProvidersAndMetadata()
    {
        var target = Manga.Create("Overgeared", "Unknown", "Manhwa", "Komiku");
        var source = Manga.Create(
            "Overgeared",
            "Dong-Wook Lee",
            "Manhwa",
            "MangaBaka",
            malId: 147727,
            anilistId: 117460,
            mangaBakaId: 833,
            externalProviders:
            [
                new("anilist", "117460", 7.7, 7.7),
                new("my_anime_list", "147727", 7.72, 7.72)
            ],
            genres: ["Action"],
            synonyms: ["Tempal"]);

        target.UpdateFromExternalMetadata(source);

        target.MangaBakaId.Should().Be(833);
        target.AnilistId.Should().Be(117460);
        target.MalId.Should().Be(147727);
        target.Author.Should().Be("Dong-Wook Lee");
        target.Genres.Should().Contain("Action");
        target.Synonyms.Should().Contain("Tempal");
        target.Rating.Should().Be(7.71);
    }
}
