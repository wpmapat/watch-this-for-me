using WatchThisForMe.Core.Executions;

namespace WatchThisForMe.Infrastructure.Monitoring;

// Saves a run's story as it happens, so a page following a check sees each step appear (and
// what's running right now), and a run that dies midway still shows how far it got.
// Best effort: if a progress save fails, the check carries on - the save at the end of the
// run is the one that counts, and a database problem will surface there anyway.
public class RunRecorder(WatchExecution execution, IWatchExecutionRepository repository)
{
    public async Task StartingAsync(string whatsHappening, CancellationToken cancellationToken)
    {
        execution.CurrentStep = whatsHappening;
        execution.CurrentStepStartedAt = DateTimeOffset.UtcNow;
        await SaveAsync(cancellationToken);
    }

    public async Task FinishedAsync(ExecutionStep step, CancellationToken cancellationToken)
    {
        execution.Steps.Add(step);
        execution.CurrentStep = null;
        execution.CurrentStepStartedAt = null;
        await SaveAsync(cancellationToken);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await repository.UpdateAsync(execution, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Progress only - see the class comment.
        }
    }
}
