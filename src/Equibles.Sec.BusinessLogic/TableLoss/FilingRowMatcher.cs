namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>Finds which stored row is which original row, in order.</summary>
internal static class FilingRowMatcher
{
    /// <summary>
    /// Row pairs scored in one match at most, so two tables of 4,000 rows: 16 MB and some seconds of work. The
    /// longest release measured has a few hundred rows; a page with more than this is not compared.
    /// </summary>
    public const long MaxPairs = 16_000_000;

    private const double SameRow = 4;
    private const double Enough = 0.5;

    /// <summary>For each original row, the index of the stored row that is the same one, or -1.</summary>
    /// <param name="strict">Rows of any table: only the same row, not one that merely resembles it.</param>
    /// <returns>Null when the two are too long to match.</returns>
    public static int[] Pair(
        IReadOnlyList<FilingTextRow> original,
        IReadOnlyList<FilingTextRow> stored,
        bool strict = false
    )
    {
        // Equal rows at both ends pair with each other in any best match, which leaves nothing of a whole table.
        var start = 0;
        while (
            start < original.Count
            && start < stored.Count
            && original[start].RowKey == stored[start].RowKey
        )
            start++;
        var end = 0;
        while (
            end < original.Count - start
            && end < stored.Count - start
            && original[^(end + 1)].RowKey == stored[^(end + 1)].RowKey
        )
            end++;

        var left = original.Count - start - end;
        var right = stored.Count - start - end;
        if ((long)left * right > MaxPairs)
            return null;

        var numbers = new Dictionary<string, int>();
        var originalKeys = original
            .Skip(start)
            .Take(left)
            .Select(row => new RowKey(row, numbers))
            .ToArray();
        var storedKeys = stored
            .Skip(start)
            .Take(right)
            .Select(row => new RowKey(row, numbers))
            .ToArray();
        var middle = OrderedMatch.Pair(
            left,
            right,
            (i, j) => Likeness(originalKeys[i], storedKeys[j], strict)
        );

        return Enumerable
            .Range(0, original.Count)
            .Select(i =>
                i < start ? i
                : i >= start + left ? i - original.Count + stored.Count
                : middle[i - start] < 0 ? -1
                : middle[i - start] + start
            )
            .ToArray();
    }

    private static double Likeness(RowKey original, RowKey stored, bool strict)
    {
        if (original.Text == stored.Text)
            return SameRow;

        var figures = Shared(original.Figures, stored.Figures);
        var allFigures = figures >= 1 && original.Figures.Length > 1;
        if (original.Label != 0 && original.Label == stored.Label && (!strict || figures >= Enough))
            return 2 + figures;
        // Every one of several figures says more than a label does, which may be lost or stand in another row.
        if (allFigures)
            return 1.75;
        if (strict)
            return 0;
        var likeness = Math.Max(figures, Shared(original.Words, stored.Words));
        return likeness >= Enough ? likeness : 0;
    }

    // The part of the original's items the stored row holds; both are sorted.
    private static double Shared(int[] original, int[] stored)
    {
        if (original.Length == 0)
            return 0;
        var shared = 0;
        for (int i = 0, j = 0; i < original.Length && j < stored.Length; )
        {
            if (original[i] == stored[j])
            {
                shared++;
                i++;
                j++;
            }
            else if (original[i] < stored[j])
                i++;
            else
                j++;
        }
        return (double)shared / original.Length;
    }

    /// <summary>A row as numbers, so that scoring a pair allocates nothing.</summary>
    private readonly struct RowKey
    {
        public RowKey(FilingTextRow row, Dictionary<string, int> numbers)
        {
            Text = Number(row.RowKey, numbers);
            Label = row.LabelKey.Length == 0 ? 0 : Number(row.LabelKey, numbers);
            Words = Sorted(row.Words, numbers);
            Figures = Sorted(
                row.Figures.Where(figure => !figure.IsNil).Select(figure => figure.Digits),
                numbers
            );
        }

        public int Text { get; }

        public int Label { get; }

        public int[] Words { get; }

        public int[] Figures { get; }

        private static int[] Sorted(IEnumerable<string> items, Dictionary<string, int> numbers) =>
            items.Select(item => Number(item, numbers)).Order().ToArray();

        private static int Number(string item, Dictionary<string, int> numbers)
        {
            if (!numbers.TryGetValue(item, out var number))
                numbers[item] = number = numbers.Count + 1;
            return number;
        }
    }
}
