using System.Text;
using DiffPlex;
using DiffPlex.Model;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace WatchThisForMe.Infrastructure.Diffing;

public static class TextDiffer
{
    private const int MaxDiffLines = 50;
    private const int MaxCharacters = 4000;

    // Words in a row, identical on both sides, before a re-split line counts as "same text". Short
    // runs repeat by coincidence (a status page's "API" / "Operational"); five words in order don't.
    internal const int MinSameRun = 5;

    // Above this, skip the word pass (it compares every word of the changed lines).
    private const int MaxWordsToCompare = 40_000;

    public static string Summarize(string previous, string current)
    {
        var diff = InlineDiffBuilder.Diff(previous, current);
        var changedLines = diff.Lines
            .Where(line => line.Type is ChangeType.Inserted or ChangeType.Deleted)
            .ToList();

        if (changedLines.Count == 0)
        {
            return string.Empty;
        }

        // A redesign puts the same text on different lines ("v1.1" + "Faster startup" became
        // "v1.1 Faster startup"), and the AI read the re-joined old release as new in 5 of 5 runs.
        var sameText = OnlyResplit(changedLines);
        var shown = changedLines.Where((_, i) => !sameText.Contains(i)).ToList();
        if (shown.Count == 0)
        {
            return string.Empty; // every word is where it was - only the line breaks changed
        }

        var builder = new StringBuilder();

        for (var i = 0; i < shown.Count; i++)
        {
            if (i >= MaxDiffLines)
            {
                builder.AppendLine($"... ({shown.Count - i} more changed lines omitted)");
                break;
            }

            var prefix = shown[i].Type == ChangeType.Inserted ? "+" : "-";
            builder.AppendLine($"{prefix} {shown[i].Text}");
        }

        if (sameText.Count > 0)
        {
            builder.AppendLine($"({sameText.Count} changed lines left out: their text is on both the old and new page, word for word - only how it is split into lines changed)");
        }

        var result = builder.ToString().TrimEnd();
        return result.Length > MaxCharacters ? result[..MaxCharacters] + "... (truncated)" : result;
    }

    // Indexes of changed lines that only moved: each lies whole inside one run of at least MinSameRun
    // words that is the same, in the same order, among the removed and the added lines - and so does
    // every line its words moved to. Real pages showed why each part matters:
    // - one run, not several: OpenAI's docs show their nav menu twice; a changed copy's halves matched
    //   runs around its neighbour, which hid a line that had really changed ("Training" was added);
    // - its partner must be pure too: a sentence appended to an old line ("MyLib 2.0 Release Notes ...
    //   BREAKING CHANGE: ...") hid the old line, so the whole line - old release name included -
    //   looked new. Keeping both shows exactly what was added.
    private static HashSet<int> OnlyResplit(List<DiffPiece> changedLines)
    {
        var removed = Words(changedLines, ChangeType.Deleted);
        var added = Words(changedLines, ChangeType.Inserted);
        if (removed.Count == 0 || added.Count == 0 || removed.Count + added.Count > MaxWordsToCompare)
        {
            return [];
        }

        // One word per line, so the line differ compares words.
        var result = Differ.Instance.CreateLineDiffs(
            string.Join('\n', removed.Select(w => w.Word)), string.Join('\n', added.Select(w => w.Word)), ignoreWhitespace: false);

        // For each word: the number of the long-enough run it's in (0 = none), and its matching word.
        var runOfRemoved = new int[removed.Count];
        var runOfAdded = new int[added.Count];
        var partnerOfRemoved = new int[removed.Count];
        var partnerOfAdded = new int[added.Count];
        int a = 0, b = 0, runNumber = 0;
        foreach (var block in result.DiffBlocks.Append(new DiffBlock(removed.Count, 0, added.Count, 0)))
        {
            var run = block.DeleteStartA - a; // the unchanged stretch before this block
            if (run >= MinSameRun)
            {
                runNumber++;
                for (var k = 0; k < run; k++)
                {
                    runOfRemoved[a + k] = runOfAdded[b + k] = runNumber;
                    partnerOfRemoved[a + k] = b + k;
                    partnerOfAdded[b + k] = a + k;
                }
            }

            a = block.DeleteStartA + block.DeleteCountA;
            b = block.InsertStartB + block.InsertCountB;
        }

        var removedInOneRun = InOneRun(removed, runOfRemoved);
        var addedInOneRun = InOneRun(added, runOfAdded);

        var moved = new HashSet<int>();
        AddWhenPartnersMovedToo(removed, removedInOneRun, partnerOfRemoved, added, addedInOneRun, moved);
        AddWhenPartnersMovedToo(added, addedInOneRun, partnerOfAdded, removed, removedInOneRun, moved);
        return moved;
    }

    private static List<(string Word, int Line)> Words(List<DiffPiece> changedLines, ChangeType type) =>
        changedLines
            .Select((line, index) => (line, index))
            .Where(x => x.line.Type == type)
            .SelectMany(x => (x.line.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => (w, x.index)))
            .ToList();

    private static HashSet<int> InOneRun(List<(string Word, int Line)> words, int[] runOf) =>
        words.Select((w, i) => (w.Line, Run: runOf[i]))
            .GroupBy(x => x.Line)
            .Where(line => line.First().Run != 0 && line.All(x => x.Run == line.First().Run))
            .Select(line => line.Key)
            .ToHashSet();

    private static void AddWhenPartnersMovedToo(
        List<(string Word, int Line)> words, HashSet<int> inOneRun, int[] partnerOf,
        List<(string Word, int Line)> otherWords, HashSet<int> otherInOneRun, HashSet<int> moved)
    {
        foreach (var line in words.Select((w, i) => (w.Line, Index: i)).GroupBy(x => x.Line))
        {
            if (inOneRun.Contains(line.Key) && line.All(x => otherInOneRun.Contains(otherWords[partnerOf[x.Index]].Line)))
            {
                moved.Add(line.Key);
            }
        }
    }
}
