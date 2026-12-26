using System.Security.Cryptography;
using System.Text;
using Equibles.Sec.Repositories.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>One daily selection. Keep the best priorities seen, including late groups after overflow.</summary>
internal sealed class ReportReplayBatch(DateOnly utcDate)
{
    internal const int Capacity = 4096;

    // Round is local to an attempt count and a group. No group gets its second turn
    // until every group at that attempt count has had its first.
    internal readonly record struct Candidate(
        ReportKey Key,
        Guid DocumentId,
        int Attempts,
        int Round,
        Guid GroupOrder
    )
    {
        internal (int, int, Guid, Guid) Priority => (Attempts, Round, GroupOrder, DocumentId);
    }

    private readonly SortedSet<Candidate> _selected = new(
        Comparer<Candidate>.Create((left, right) => left.Priority.CompareTo(right.Priority))
    );
    private readonly HashSet<Guid> _ids = [];

    internal int Eligible { get; private set; }
    internal int Truncated => Eligible - _selected.Count;
    internal IEnumerable<Candidate> Candidates => _selected;

    internal void Admit(IReadOnlyList<ReportCopy> copies)
    {
        if (copies.Count == 0)
            return;
        var key = copies[0].Key;
        // A daily permutation also rotates the front of a truncated pass if no
        // reservation succeeded yesterday. Do not rely on process-randomized hash codes.
        var seed = FormattableString.Invariant(
            $"{utcDate.DayNumber}/{key.EquityIssuerId:N}/{key.DocumentType.Value}/{key.ReportingForDate.DayNumber}"
        );
        var order = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(seed)).AsSpan(0, 16));
        foreach (var level in copies.GroupBy(copy => copy.Attempts))
        {
            var members = level.OrderBy(copy => copy.DocumentId).ToArray();
            for (var round = 0; round < members.Length; round++)
            {
                var id = members[(utcDate.DayNumber + round) % members.Length].DocumentId;
                // A concurrent move can bring a previously selected copy into a later group.
                if (_ids.Contains(id))
                    continue;
                Eligible++;
                var candidate = new Candidate(key, id, level.Key, round, order);
                if (_selected.Count == Capacity)
                {
                    var last = _selected.Max;
                    if (candidate.Priority.CompareTo(last.Priority) >= 0)
                        continue;
                    _selected.Remove(last);
                    _ids.Remove(last.DocumentId);
                }
                _selected.Add(candidate);
                _ids.Add(id);
            }
        }
    }
}
