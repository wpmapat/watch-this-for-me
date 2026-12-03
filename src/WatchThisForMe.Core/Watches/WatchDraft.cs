namespace WatchThisForMe.Core.Watches;

// IsWatchRequest: false when the sentence isn't asking to watch anything ("make me a sandwich");
// the other fields are then meaningless. SourceGuessed: the address isn't in the user's words -
// the AI filled it in - so the user must be told and should check it.
public record WatchDraft(
    string Name,
    string Source,
    SourceType SourceType,
    TimeSpan CheckFrequency,
    string MeaningfulChangeCriteria,
    string? InvestigationInstructions,
    NotificationPolicy NotificationPolicy,
    NotificationChannel NotificationChannel,
    bool IsWatchRequest = true,
    bool SourceGuessed = false);
