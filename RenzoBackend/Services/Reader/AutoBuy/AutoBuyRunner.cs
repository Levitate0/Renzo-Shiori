using System.Collections.Concurrent;
using RenzoBackend.Models.Database;

namespace RenzoBackend.Services.Reader.AutoBuy;

/// <summary>
/// Runs <see cref="ChapterAutoBuyService"/> in the background: a purchase that
/// has to sign the browser in first outlasts the tunnel's 100-second request
/// limit. The reader starts it and polls <see cref="Status"/>.
/// </summary>
public class AutoBuyRunner
{
    // Per reader: one person's "auto-buy is off for you" or dry run is not
    // another's answer (review finding 76).
    private readonly ConcurrentDictionary<(Guid Series, decimal Chapter, Guid User), AutoBuyResultDto> _runs = new();
    // Per chapter: a purchase serves everyone, so two readers never buy twice.
    private readonly ConcurrentDictionary<(Guid, decimal), AutoBuyResultDto> _buying = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<AutoBuyRunner> _logger;

    public AutoBuyRunner(IServiceScopeFactory scopes, ILogger<AutoBuyRunner> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public AutoBuyResultDto? Status(Guid seriesId, decimal chapter, Guid userId) =>
        _runs.TryGetValue((seriesId, chapter, userId), out AutoBuyResultDto? r) ? r : null;

    /// <summary>
    /// Starts a purchase, or returns the one already running for this chapter.
    /// The checks that need no browser come first, so auto-buy being off (or a
    /// reason it can't buy) is answered at once: "running" is what the readers
    /// show as "Auto-buy is buying this chapter…", and it used to come back for
    /// every paid chapter, auto-buy on or not, until the first poll said "off".
    /// </summary>
    public async Task<AutoBuyResultDto> StartAsync(Guid seriesId, decimal chapter, UserEntity? requester, bool dryRun, CancellationToken token)
    {
        var key = (seriesId, chapter, requester?.Id ?? Guid.Empty);
        if (_runs.TryGetValue(key, out AutoBuyResultDto? existing) && existing.Status == "running")
            return existing;
        using (IServiceScope scope = _scopes.CreateScope())
        {
            AutoBuyResultDto? answer = await scope.ServiceProvider.GetRequiredService<ChapterAutoBuyService>()
                .PrecheckAsync(seriesId, chapter, requester, token, dryRun).ConfigureAwait(false);
            if (answer != null)
                return _runs.AddOrUpdate(key, answer, (_, old) => old.Status == "running" ? old : answer);
        }

        var running = new AutoBuyResultDto { Status = "running" };
        if (!dryRun)
        {
            AutoBuyResultDto shared = _buying.GetOrAdd((seriesId, chapter), running);
            if (!ReferenceEquals(shared, running))
            {
                // Someone else's purchase of this chapter is under way: wait on it.
                _runs[key] = shared;
                // Finished in between? Then its outcome was handed out without
                // this entry; drop it so the next poll asks again.
                if (!_buying.TryGetValue((seriesId, chapter), out AutoBuyResultDto? still) || !ReferenceEquals(still, shared))
                    _runs.TryRemove(new KeyValuePair<(Guid, decimal, Guid), AutoBuyResultDto>(key, shared));
                return shared;
            }
        }
        AutoBuyResultDto current = _runs.AddOrUpdate(key, running,
            (_, old) => old.Status == "running" ? old : running);
        if (!ReferenceEquals(current, running))
        {
            if (!dryRun) _buying.TryRemove(new KeyValuePair<(Guid, decimal), AutoBuyResultDto>((seriesId, chapter), running));
            return current;
        }

        _ = Task.Run(async () =>
        {
            AutoBuyResultDto result;
            try
            {
                using IServiceScope scope = _scopes.CreateScope();
                var buyer = scope.ServiceProvider.GetRequiredService<ChapterAutoBuyService>();
                result = await buyer.TryBuyAsync(seriesId, chapter, requester, CancellationToken.None, dryRun).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-buy failed for {SeriesId} ch {Chapter}", seriesId, chapter);
                result = new AutoBuyResultDto
                {
                    Status = "failed", Reason = "unavailable",
                    Message = "Something went wrong while buying this chapter automatically.",
                };
            }
            // Out of the in-flight map first, so a reader joining from now on
            // sees it is over; then everyone who joined gets the outcome.
            if (!dryRun) _buying.TryRemove(new KeyValuePair<(Guid, decimal), AutoBuyResultDto>((seriesId, chapter), running));
            foreach (var kv in _runs)
                if (ReferenceEquals(kv.Value, running))
                    _runs.TryUpdate(kv.Key, result, running);
        });
        return running;
    }
}
