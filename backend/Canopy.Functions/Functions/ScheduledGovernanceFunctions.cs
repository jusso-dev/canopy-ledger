using Canopy.Core.Domain;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Canopy.Functions.Functions;

public sealed class ScheduledGovernanceFunctions
{
    private readonly ScheduledSyncRunner _syncRunner;
    private readonly ILogger<ScheduledGovernanceFunctions> _logger;

    public ScheduledGovernanceFunctions(
        ScheduledSyncRunner syncRunner,
        ILogger<ScheduledGovernanceFunctions> logger)
    {
        _syncRunner = syncRunner;
        _logger = logger;
    }

    [Function("ScheduledGovernanceSync")]
    public async Task Run(
        [TimerTrigger("%CANOPY_SYNC_CRON%")] TimerInfo timer,
        CancellationToken ct)
    {
        _ = timer;
        await ExecuteSyncAsync(ct);
    }

    public async Task<ScheduledSyncResult> ExecuteSyncAsync(CancellationToken ct = default)
    {
        var result = await _syncRunner.ExecuteAsync(ct);

        if (!result.ScanSucceeded)
        {
            if (result.IsTransientConflict)
            {
                _logger.LogWarning(
                    "Scheduled governance sync skipped notifications after inventory scan conflict ({ErrorType}).",
                    result.ErrorType);
            }
            else
            {
                _logger.LogError(
                    "Scheduled governance sync failed during inventory scan ({ErrorType}); notifications were skipped.",
                    result.ErrorType);
            }
        }
        else if (result.ErrorType is not null)
        {
            _logger.LogError(
                "Scheduled governance sync scanned {ResourceCount} resources, but notification dispatch failed ({ErrorType}).",
                result.ResourcesDiscovered,
                result.ErrorType);
        }
        else
        {
            _logger.LogInformation(
                "Scheduled governance sync completed: {ResourceCount} resources scanned, {NotificationCount} notifications processed.",
                result.ResourcesDiscovered,
                result.NotificationResults.Count);
        }

        return result;
    }
}
