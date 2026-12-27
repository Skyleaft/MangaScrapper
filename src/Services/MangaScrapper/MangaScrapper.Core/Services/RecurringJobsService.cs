using Hangfire;
using Hangfire.Storage;
using MangaScrapper.Core.BackgroundJobs;
using MangaScrapper.Core.Common.Abstractions;
using MangaScrapper.Core.Persistence;
using MangaScrapper.Core.Persistence.Documents;
using MangaScrapper.Core.Scrapers;
using MongoDB.Driver;
using RecurringJobDto = MangaScrapper.Core.Features.RecurringJobs.GetRecurringJobs.RecurringJobDto;
using WatcherStatusDto = MangaScrapper.Core.Features.RecurringJobs.GetRecurringJobs.WatcherStatusDto;

namespace MangaScrapper.Core.Services;

public class RecurringJobsService(
    IRecurringJobManager recurringJobManager,
    MangaMongoDbContext dbContext,
    IServiceProvider serviceProvider) : IRecurringJobsService
{
    public async Task<List<RecurringJobDto>> GetRecurringJobsAsync(CancellationToken ct = default)
    {
        var connection = JobStorage.Current.GetConnection();
        var recurringJobs = connection.GetRecurringJobs();

        var watcherStates = await dbContext.WatcherStates
            .Find(Builders<WatcherStateDocument>.Filter.Empty)
            .ToListAsync(ct);

        var watcherByProvider = watcherStates.ToDictionary(
            x => x.Provider,
            StringComparer.OrdinalIgnoreCase);

        using var scope = serviceProvider.CreateScope();

        var jobs = recurringJobs.Select(j =>
        {
            var (scrapLastTotalPage, provider) = ExtractJobParameters(j);
            var providerKey = provider?.ToLowerInvariant();

            var isWatcher = false;
            WatcherStatusDto? watcherStatus = null;

            if (!string.IsNullOrWhiteSpace(providerKey))
            {
                var scrapper = scope.ServiceProvider.GetKeyedService<IScrapperService>(providerKey);
                isWatcher = scrapper is ILatestFeedWatcher;

                if (watcherByProvider.TryGetValue(providerKey, out var state))
                {
                    watcherStatus = new WatcherStatusDto(
                        state.LastSeenPublishedAt,
                        state.LastCheckedAt,
                        state.LastPagesScanned,
                        state.LastEnqueuedCount);
                }
            }

            return new RecurringJobDto(
                j.Id,
                j.Cron,
                j.Queue,
                j.NextExecution,
                j.LastExecution,
                j.LastJobState,
                j.CreatedAt,
                providerKey,
                scrapLastTotalPage,
                isWatcher,
                watcherStatus
            );
        }).ToList();

        return jobs;
    }

    private static (int? ScrapLastTotalPage, string? Provider) ExtractJobParameters(Hangfire.Storage.RecurringJobDto job)
    {
        var args = job.Job?.Args;
        if (args == null || args.Count < 2)
            return (null, null);

        int? pages = args[0] switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null
        };

        var provider = args[1]?.ToString()?.Trim();
        return (pages, string.IsNullOrWhiteSpace(provider) ? null : provider);
    }

    public Task CreateOrUpdateLatestChapterScrapingJobAsync(string jobId, string cronExpression, string provider, int scrapLastTotalPage, CancellationToken ct = default)
    {
        recurringJobManager.AddOrUpdate<LatestChapterScrapingJob>(
            jobId,
            job => job.ExecuteAsync(scrapLastTotalPage, provider, CancellationToken.None),
            cronExpression
        );
        return Task.CompletedTask;
    }

    public Task DeleteRecurringJobAsync(string jobId, CancellationToken ct = default)
    {
        recurringJobManager.RemoveIfExists(jobId);
        return Task.CompletedTask;
    }

    public Task TriggerRecurringJobAsync(string jobId, CancellationToken ct = default)
    {
        recurringJobManager.Trigger(jobId);
        return Task.CompletedTask;
    }
}
