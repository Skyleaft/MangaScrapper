using Hangfire;
using MangaScrapper.Core.Aggregates;
using MangaScrapper.Core.BackgroundJobs;
using MangaScrapper.Core.Common.Abstractions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NovaStack.SharedKernel.Results;

namespace MangaScrapper.Core.Features.Dashboard.SyncMangaBaka;

public record SyncMangaBakaCommand : ICommand<Unit>;

internal sealed class SyncMangaBakaCommandHandler(IBackgroundJobClient backgroundJobClient)
    : ICommandHandler<SyncMangaBakaCommand, Unit>
{
    public Task<Result<Unit>> Handle(SyncMangaBakaCommand command, CancellationToken ct)
    {
        backgroundJobClient.Enqueue<SyncMangaBakaJob>(job => job.ExecuteAsync(CancellationToken.None));
        return Task.FromResult(Result.Success(Unit.Value));
    }
}

public sealed class SyncMangaBakaEndpoints : IEndpointDefinition
{
    public void DefineEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/dashboard").WithTags("Dashboard");

        group.MapPost("/sync-mangabaka", async (ISender sender, CancellationToken ct) =>
        {
            var res = await sender.Send(new SyncMangaBakaCommand(), ct);
            return res.IsSuccess ? Results.Accepted() : res.Error.ToHttpResult();
        }).RequireAuthorization(User.UserRoles.SuperUser).WithName("SyncMangaBaka");
    }
}
