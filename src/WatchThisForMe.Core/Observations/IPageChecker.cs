namespace WatchThisForMe.Core.Observations;

// Answers "is this the page the watch is about?" by looking at the page itself - not at a
// change, like IChangeClassifier. Asked when a watch reads an address for the first time: its
// first check, a new redirect, or after the user edits the address. Without it, a "not found"
// page that answers 200 became a watch's starting point unseen (green while broken), and every
// redirect looked equally alarming whether the page had simply moved or was gone.
public interface IPageChecker
{
    Task<PageCheck> CheckAsync(string pageText, string address, string meaningfulChangeCriteria, CancellationToken cancellationToken = default);
}

// Reason: one sentence - what the page is, and if it looks wrong, what it shows instead.
public record PageCheck(bool LooksRight, string Reason);
