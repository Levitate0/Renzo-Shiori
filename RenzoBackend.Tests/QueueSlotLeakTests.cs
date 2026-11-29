using System.Collections.Concurrent;
using RenzoBackend.Services.Background;
using Xunit;

namespace RenzoBackend.Tests;

// Review finding 1 (2026-11-28): a failed "mark Running" write kept the job's
// slot forever, and the Default queue sat at 10/10 slots held.
public class QueueSlotLeakTests
{
    [Fact]
    public async Task Failed_status_write_releases_the_slot()
    {
        var running = new ConcurrentDictionary<string, byte>();
        running.TryAdd("job-1", 0);

        Exception? failed = await JobQueueHostedService.MarkRunningOrReleaseAsync(running, "job-1",
            () => throw new InvalidOperationException("database is locked"), CancellationToken.None);

        Assert.NotNull(failed);
        Assert.False(running.ContainsKey("job-1"));
    }

    [Fact]
    public async Task Successful_status_write_keeps_the_slot()
    {
        var running = new ConcurrentDictionary<string, byte>();
        running.TryAdd("job-1", 0);

        Exception? failed = await JobQueueHostedService.MarkRunningOrReleaseAsync(running, "job-1",
            () => Task.CompletedTask, CancellationToken.None);

        Assert.Null(failed);
        Assert.True(running.ContainsKey("job-1"));
    }

    [Fact]
    public async Task Shutdown_still_releases_the_slot_and_rethrows()
    {
        var running = new ConcurrentDictionary<string, byte>();
        running.TryAdd("job-1", 0);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            JobQueueHostedService.MarkRunningOrReleaseAsync(running, "job-1",
                () => throw new OperationCanceledException(), cts.Token));
        Assert.False(running.ContainsKey("job-1"));
    }
}

// Review finding 90: a catalogue refresh paged until the job deadline killed
// it, so it never saved. It must stop paging with time left to save.
public class CatalogueRefreshBudgetTests
{
    [Fact]
    public void Paging_stops_well_before_the_job_deadline()
    {
        Assert.True(RenzoBackend.Services.Series.SeriesCommandService.PagingBudget
                    <= JobQueueHostedService.MaxJobDuration / 2);
    }
}
