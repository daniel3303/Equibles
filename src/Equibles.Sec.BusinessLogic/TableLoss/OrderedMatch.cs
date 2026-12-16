namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>Pairs two ordered lists so that no pair crosses another and the pairs' total score is highest.</summary>
internal static class OrderedMatch
{
    /// <summary>For each item on the left, the index of its partner on the right, or -1.</summary>
    /// <param name="score">How alike two items are; zero or less never pairs them.</param>
    public static int[] Pair(int leftCount, int rightCount, Func<int, int, double> score)
    {
        var scores = new double[leftCount, rightCount];
        var best = new double[leftCount + 1, rightCount + 1];
        for (var left = leftCount - 1; left >= 0; left--)
        {
            for (var right = rightCount - 1; right >= 0; right--)
            {
                var pair = score(left, right);
                scores[left, right] = pair;
                var skip = Math.Max(best[left + 1, right], best[left, right + 1]);
                best[left, right] =
                    pair > 0 ? Math.Max(skip, pair + best[left + 1, right + 1]) : skip;
            }
        }

        var partners = new int[leftCount];
        Array.Fill(partners, -1);
        for (int left = 0, right = 0; left < leftCount && right < rightCount; )
        {
            var pair = scores[left, right];
            if (pair > 0 && best[left, right] == pair + best[left + 1, right + 1])
                partners[left++] = right++;
            else if (best[left, right] == best[left + 1, right])
                left++;
            else
                right++;
        }
        return partners;
    }
}
