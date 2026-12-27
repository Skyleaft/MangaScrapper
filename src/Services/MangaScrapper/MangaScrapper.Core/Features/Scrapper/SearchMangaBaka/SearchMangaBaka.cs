using MangaScrapper.Core.Common.Abstractions;
using MangaScrapper.Core.RateLimiting;
using Mapster;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NovaStack.Contracts.Responses;
using NovaStack.SharedKernel.Results;

namespace MangaScrapper.Core.Features.Scrapper.SearchMangaBaka;

public record SearchMangaBakaQuery(string Title, int? MangaBakaId = null) : IQuery<List<MangaSummaryResponse>>;
public record SearchUnifiedMetadataQuery(string Title, int? MangaBakaId = null, int? AnilistId = null) : IQuery<List<MangaSummaryResponse>>;

internal sealed class SearchMangaBakaQueryHandler(
    IExternalMetadataService externalMetadataService)
    : IQueryHandler<SearchMangaBakaQuery, List<MangaSummaryResponse>>
{
    public async Task<Result<List<MangaSummaryResponse>>> Handle(SearchMangaBakaQuery query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Title) && !query.MangaBakaId.HasValue)
            return new List<MangaSummaryResponse>();

        try
        {
            var mangas = await externalMetadataService.SearchMangaBakaAsync(query.Title, query.MangaBakaId, ct);
            return mangas.Adapt<List<MangaSummaryResponse>>();
        }
        catch (Exception ex)
        {
            return Error.Failure("MangaBaka.SearchFailed", ex.Message);
        }
    }
}

internal sealed class SearchUnifiedMetadataQueryHandler(
    IExternalMetadataService externalMetadataService)
    : IQueryHandler<SearchUnifiedMetadataQuery, List<MangaSummaryResponse>>
{
    public async Task<Result<List<MangaSummaryResponse>>> Handle(SearchUnifiedMetadataQuery query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query.Title) && !query.MangaBakaId.HasValue && !query.AnilistId.HasValue)
            return new List<MangaSummaryResponse>();

        try
        {
            var mangas = await externalMetadataService.SearchMetadataAsync(query.Title, query.MangaBakaId, query.AnilistId, ct);
            return mangas.Adapt<List<MangaSummaryResponse>>();
        }
        catch (Exception ex)
        {
            return Error.Failure("Metadata.SearchFailed", ex.Message);
        }
    }
}

public sealed class SearchMangaBakaEndpoints : IEndpointDefinition
{
    public void DefineEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/scrapper")
            .WithTags("Scrapper")
            .RequireRateLimiting(RateLimitPolicies.Scraping);

        group.MapGet("/mangabaka/search", async (string title, int? mangaBakaId, ISender sender, CancellationToken ct) =>
        {
            var res = await sender.Send(new SearchMangaBakaQuery(title, mangaBakaId), ct);
            return res.IsSuccess ? Results.Ok(ApiResponse.Ok(res.Value)) : res.Error.ToHttpResult();
        }).WithName("SearchMangaBakaManga");

        group.MapGet("/metadata/search", async (string title, int? mangaBakaId, int? anilistId, ISender sender, CancellationToken ct) =>
        {
            var res = await sender.Send(new SearchUnifiedMetadataQuery(title, mangaBakaId, anilistId), ct);
            return res.IsSuccess ? Results.Ok(ApiResponse.Ok(res.Value)) : res.Error.ToHttpResult();
        }).WithName("SearchUnifiedMetadata");
    }
}
