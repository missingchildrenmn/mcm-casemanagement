namespace Mcm.CaseManager.Business.Reports;

/// <summary>
/// RPT-5: hides small counts so a family can't be picked out. A count from 1 up to one less than
/// the smallest count shown becomes "fewer than" it (0 is shown: it says nothing about anyone).
/// So that a hidden count can't be worked out from a total, a row or column of a table with
/// exactly one hidden count also hides its next smallest count (secondary suppression).
/// </summary>
public static class SmallCounts
{
    /// <summary>How a hidden count is shown, for a smallest count of <paramref name="min"/>.</summary>
    public static string Hidden(int min) => $"<{min}";

    /// <summary>How a count hidden only so another can't be worked out is shown: it isn't small.</summary>
    public const string Withheld = "–";

    public static bool IsSmall(int count, int min) => count > 0 && count < min;

    /// <summary>A count as shown after <see cref="Suppress"/>: hidden as small, withheld, or the number.</summary>
    public static string Show(int count, int min, bool hidden)
        => !hidden ? Show(count, min) : IsSmall(count, min) ? Hidden(min) : Withheld;

    /// <summary>A count as shown: the number, or hidden.</summary>
    public static string Show(int count, int min) => IsSmall(count, min) ? Hidden(min) : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Which cells of a table to hide. Cells are (row, column, count); a one-way table has one
    /// column. Every row is checked, and every column when <paramref name="checkColumns"/> (its
    /// total is shown here or elsewhere). <paramref name="forced"/> cells are hidden whatever their count.
    /// </summary>
    public static bool[] Suppress(IReadOnlyList<(string Row, string Column, int Count)> cells, int min,
        bool checkColumns = true, IReadOnlySet<int>? forced = null)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var hidden = cells.Select((c, i) => IsSmall(c.Count, min) || forced?.Contains(i) == true).ToArray();
        var lines = cells.Select((c, i) => (Key: "r:" + c.Row, i))
            .Concat(checkColumns ? cells.Select((c, i) => (Key: "c:" + c.Column, i)) : [])
            .GroupBy(x => x.Key, x => x.i)
            .Where(g => g.Count() > 1)
            .Select(g => g.ToArray())
            .ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var line in lines)
            {
                if (line.Count(i => hidden[i]) != 1)
                    continue;
                // The next smallest count that isn't 0 goes too; with none, the line's total
                // is the hidden count itself, which is then small and hidden wherever it shows.
                var next = line.Where(i => !hidden[i] && cells[i].Count > 0)
                    .OrderBy(i => cells[i].Count).ThenBy(i => i).Cast<int?>().FirstOrDefault();
                if (next is { } n)
                {
                    hidden[n] = true;
                    changed = true;
                }
            }
        }
        while (changed);
        return hidden;
    }
}
