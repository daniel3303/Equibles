using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.BusinessLogic.Models;

/// <summary>
/// The filers with a 13F rollup in one quarter. Requests share one instance, so nothing changes it once built.
/// </summary>
public sealed class QuarterFilers
{
    // True once any of the filer's rollups shows its holdings.
    private readonly Dictionary<Guid, bool> _filed;

    public QuarterFilers(IEnumerable<QuarterFilingEvidence> evidence)
    {
        _filed = [];
        foreach (var row in evidence)
            _filed[row.InstitutionalHolderId] =
                row.HasFiledEvidence || _filed.GetValueOrDefault(row.InstitutionalHolderId);
    }

    /// <summary>The filer has any 13F rollup in the quarter.</summary>
    public bool HasFiled(Guid holderId) => _filed.ContainsKey(holderId);

    /// <summary>A rollup of the filer meets <see cref="QuarterFilingEvidence.HasFiledEvidence"/>.</summary>
    public bool HasFiledEvidence(Guid holderId) => _filed.GetValueOrDefault(holderId);
}
