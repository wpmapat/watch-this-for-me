using Microsoft.Extensions.Logging;
using WatchThisForMe.Core.Executions;
using WatchThisForMe.Core.Notifications;
using WatchThisForMe.Core.Observations;
using WatchThisForMe.Core.Preferences;
using WatchThisForMe.Core.Watches;
using WatchThisForMe.Infrastructure.Ai;
using WatchThisForMe.Infrastructure.Embeddings;
using WatchThisForMe.Infrastructure.Monitoring;

namespace WatchThisForMe.Infrastructure.Notifications;

// Turns saved changes into notices for the user. Two promises:
// - Never lost: a change that should be notified is marked "pending" when it's saved, and the
//   mark is only cleared once the notice exists (or is ruled out). If making it fails (e.g. the
//   AI is down), every later check retries - even though the page itself won't "change" again.
// - Never twice: the notice's Id is the change's Id, and the database refuses a second one. A
//   retry after a crash finds the existing notice and just clears the mark.
// Callers hold the per-watch check lock, so two runs never work on the same watch at once.
public class NotificationService(
    IObservationRepository observationRepository,
    INotificationRepository notificationRepository,
    IInvestigationAgent investigationAgent,
    IInterestProfileRepository interestProfileRepository,
    ILogger<NotificationService> logger)
{
    private const int ObservationsToScan = 10; // matches how many changes are kept per watch
    public const string SentOutcome = "Sent";

    // Should a just-saved change get a notice? Decided once, when the change is saved.
    public static bool ShouldNotify(Watch watch, Observation observation) =>
        !string.IsNullOrEmpty(observation.DiffSummary)                     // not a first snapshot / no real difference
        && observation.Category != ChangeCategories.PageUnavailable         // an error page is a health problem, not news
        && (watch.NotificationPolicy == NotificationPolicy.Always || observation.Meaningful == true);

    // Makes every notice this watch still owes. Never throws (except on cancellation): a failed
    // notice must not fail the check - it stays pending and is retried on the next check.
    // What happened is recorded on the run (its story on the history page), when given.
    public async Task NotifyPendingAsync(Watch watch, RunRecorder? run = null, CancellationToken cancellationToken = default)
    {
        var lookupStartedAt = DateTimeOffset.UtcNow;
        IReadOnlyList<Observation> recent;
        try
        {
            recent = await observationRepository.ListAsync(watch.Id, ObservationsToScan, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Couldn't look for pending notices of watch {WatchId}; will retry on the next check", watch.Id);
            await RecordAsync(run, ExecutionStep.EndingNow("Notice", lookupStartedAt, StepOutcome.Warning,
                $"Couldn't check for notices still owed ({ex.Message}). Will try again on the next check."), cancellationToken);
            return;
        }

        // Oldest first, so notices appear in the order the changes happened.
        foreach (var change in recent.Where(o => o.NotificationPending == true).OrderBy(o => o.CheckedAt))
        {
            var startedAt = DateTimeOffset.UtcNow;
            try
            {
                change.NotificationOutcome = await MakeNoticeAsync(watch, change, recent, run, cancellationToken);
                change.NotificationPending = false;
                await observationRepository.UpdateAsync(change, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't make the notice for change {ObservationId} of watch {WatchId}; will retry on the next check",
                    change.Id, watch.Id);
                await RecordAsync(run, ExecutionStep.EndingNow("Notice", startedAt, StepOutcome.Warning,
                    $"Couldn't finish the notice ({ex.Message}). The change isn't forgotten - it will be tried again on the next check."), cancellationToken);
            }
        }
    }

    // Returns the outcome to record on the change.
    private async Task<string> MakeNoticeAsync(
        Watch watch, Observation change, IReadOnlyList<Observation> recent, RunRecorder? run, CancellationToken cancellationToken)
    {
        // Made on an earlier attempt that crashed before clearing the mark: don't pay the AI again.
        if (await notificationRepository.GetAsync(change.Id, watch.Id, cancellationToken) is not null)
        {
            await RecordAsync(run, ExecutionStep.EndingNow("Notice", DateTimeOffset.UtcNow, StepOutcome.Ok, "Already sent on an earlier attempt."), cancellationToken);
            return SentOutcome;
        }

        WatchNotification notice;
        if (change.Meaningful == true)
        {
            // Second opinion with evidence: the same agent as the "Investigate" button.
            var similarPast = change.Embedding is { } embedding
                ? EmbeddingSimilarity.FindTopMatches(embedding, recent.Where(o => o.Id != change.Id), topN: 3)
                : [];
            var interests = (await interestProfileRepository.GetAsync(cancellationToken)).Interests;
            if (run is not null)
            {
                await run.StartingAsync("Investigating with its tools, then writing your notice...", cancellationToken);
            }

            var investigationStartedAt = DateTimeOffset.UtcNow;
            var result = await investigationAgent.InvestigateAsync(
                watch.Id, watch.Source, change.DiffSummary!, watch.MeaningfulChangeCriteria, similarPast, interests, cancellationToken);

            if (result.Notification is not { } found)
            {
                // The closer look disagreed with the quick classification - a false alarm avoided.
                // Its verdict is the final one, so the change no longer counts as important
                // (e.g. the dashboard's "last important change"). Saved with the outcome below.
                change.Meaningful = false;
                change.Category = result.Classification.Category;
                change.ClassificationSummary = result.Classification.Summary;
                await RecordAsync(run, ExecutionStep.EndingNow("Investigation", investigationStartedAt, StepOutcome.Ok,
                    $"On a closer look it didn't seem to matter, so no notice. {result.Classification.Summary}"), cancellationToken);
                return $"Not sent: on a closer look it didn't seem to matter. {result.Classification.Summary}";
            }

            // Agreeing has the final word too. The quick check only saw the diff: after a "can't tell"
            // it said needs_closer_look and why it couldn't tell (VS Code: "doesn't mention security"),
            // and its summaries often leave out the version (asking it to name it worked, but didn't
            // clearly leave its judgment alone - Dec 9). The notice names what was found, with evidence.
            change.Category = result.Classification.Category;
            change.ClassificationSummary = found.WhatChanged;
            await RecordAsync(run, ExecutionStep.EndingNow("Investigation", investigationStartedAt, StepOutcome.Highlight,
                $"Confirmed it matters, with {Pieces(found.Evidence.Count)} of evidence."), cancellationToken);

            notice = NewNotice(watch, change, found.WhatChanged, found.WhyItMatters, found.Confidence, [.. found.Evidence], investigated: true);
        }
        else
        {
            // "Always" policy, trivial change: summarise it without the cost of investigating.
            notice = NewNotice(watch, change,
                // The classifier's summary is AI-written from page text too, so it gets the same link check.
                PromptInjectionGuard.RemoveOffSiteLinks(change.ClassificationSummary ?? "The page changed.", watch.Source),
                "Your watch is set to tell you about every change, including minor ones.",
                change.Confidence,
                [new EvidenceItem("Page changes", change.DiffSummary!)],
                investigated: false);
        }

        var sendStartedAt = DateTimeOffset.UtcNow;
        await notificationRepository.TryCreateAsync(notice, cancellationToken); // false = already there; fine either way
        await RecordAsync(run, ExecutionStep.EndingNow("Notice", sendStartedAt, StepOutcome.Highlight,
            (notice.Investigated ? "Sent you a notice: " : "Sent you a short notice (this watch reports every change): ") + notice.WhatChanged), cancellationToken);
        return SentOutcome;
    }

    private static Task RecordAsync(RunRecorder? run, ExecutionStep step, CancellationToken cancellationToken) =>
        run?.FinishedAsync(step, cancellationToken) ?? Task.CompletedTask;

    private static string Pieces(int n) => n == 1 ? "1 piece" : $"{n} pieces";

    private static WatchNotification NewNotice(
        Watch watch, Observation change, string whatChanged, string whyItMatters, double? confidence, List<EvidenceItem> evidence, bool investigated) => new()
    {
        Id = change.Id,
        WatchId = watch.Id,
        WatchName = watch.Name,
        Source = watch.Source,
        CreatedAt = DateTimeOffset.UtcNow,
        ChangeDetectedAt = change.CheckedAt,
        Category = change.Category,
        WhatChanged = whatChanged,
        WhyItMatters = whyItMatters,
        Confidence = confidence,
        Evidence = evidence,
        Investigated = investigated,
        SuspiciousText = PromptInjectionGuard.LooksLikeInjection(change.DiffSummary ?? "")
    };
}
