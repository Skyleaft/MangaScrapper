using MangaScrapper.Core.Aggregates;

namespace MangaScrapper.Core.Common.Abstractions;

public interface IExternalMetadataService
{
    Task<List<Manga>> SearchMangaBakaAsync(string title, int? mangaBakaId = null, CancellationToken ct = default);
    Task<List<Manga>> SearchMetadataAsync(string title, int? mangaBakaId = null, int? anilistId = null, CancellationToken ct = default);
    Task<List<Manga>> SearchAnilistAsync(string title,int? anilistId=null, CancellationToken ct = default);
    Task<List<Manga>> SearchMangaUpdatesAsync(string title,int? mangaUpdateId=null, CancellationToken ct = default);
}
