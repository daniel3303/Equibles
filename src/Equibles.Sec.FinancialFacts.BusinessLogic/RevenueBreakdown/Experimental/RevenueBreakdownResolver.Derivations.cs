#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

using static RevenueResolutionReason;

public static partial class RevenueBreakdownResolver
{
    private const int MaxSourceLegs = 4_096;

    private sealed record CrossCutLeg(
        Occurrence<CrossCutRevenueEvidence> Input,
        ComparisonKey Key,
        string Member,
        string PartnerAxis,
        RevenueAxisFamily PartnerFamily,
        string PartnerMember
    );

    private sealed record PartnerCover(
        CrossCutLeg[] Legs,
        ResolvedRevenueMember[] Members,
        IReadOnlyList<uint> Masks,
        RevenueResolutionReason? Error
    );

    /// <summary>
    /// Resolves revenue on an exact raw axis, allowing reported cross-cut legs from one
    /// compatible partner axis to supply members absent from direct evidence.
    /// </summary>
    public static RevenueAxisResolution ResolveWithDerivations(
        string targetAxis,
        IEnumerable<DimensionalRevenueEvidence?> observations,
        IEnumerable<CrossCutRevenueEvidence?> crossCuts,
        IEnumerable<RevenueParentEvidence?> parents
    )
    {
        if (!IsQName(targetAxis))
            throw new ArgumentException("Supply a raw axis QName.", nameof(targetAxis));

        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(crossCuts);
        ArgumentNullException.ThrowIfNull(parents);

        var direct = OrderDirect(observations);
        var totals = OrderParents(parents);
        var cuts = InEvidenceOrder(crossCuts, row => row?.Fact)
            .ThenBy(row => row?.DimensionIndexA)
            .ThenBy(row => row?.DimensionIndexB)
            .ThenBy(row => row?.ConceptRank)
            .Select(row => new Occurrence<CrossCutRevenueEvidence>(row, row?.Fact))
            .ToArray();
        var oriented = PrepareCrossCuts(cuts, targetAxis).ToArray();
        var directFacts = direct
            .Select(row => row.Fact)
            .Concat(totals.Select(row => row.Fact))
            .OfType<RevenueFactEvidence>()
            .Where(fact => fact.Measure == RevenueBreakdownMeasure.Revenue)
            .ToArray();
        var filings = RevenueFilingIdentity.Build(
            directFacts.Concat(
                oriented.Where(leg => leg.Input.Reason is null).Select(leg => leg.Input.Fact)
            )
        );

        // A malformed filing identity can attach only through an ID known from direct
        // or parent evidence. Conflicting supplemental links leave those IDs independent.
        var directFilings = RevenueFilingIdentity
            .Build(directFacts)
            .ToDictionary(entry => entry.Key, entry => filings[entry.Key] ?? entry.Value);

        var schemes = new List<ResolvedRevenueAxisScheme>();
        var usedDirect = new HashSet<Occurrence<DimensionalRevenueEvidence>>();
        var usedCuts = new HashSet<Occurrence<CrossCutRevenueEvidence>>();
        var usedParents = new HashSet<Occurrence<RevenueParentEvidence>>();

        var directGroups = PrepareDirect(direct, directFilings)
            .Where(row => row.Axis == targetAxis)
            .ToLookup(row => row.Key);
        var cutGroups = LinkCrossCuts(oriented, filings).ToLookup(leg => leg.Key);
        var parentGroups = PrepareParents(totals, directFilings);
        var keys = directGroups
            .Select(group => group.Key)
            .Union(cutGroups.Select(group => group.Key))
            .OrderBy(key => key.Filing.Issuer, StringComparer.Ordinal)
            .ThenBy(key => key.Filing.Value, StringComparer.Ordinal)
            .ThenBy(key => key.Filing.IsAccession)
            .ThenBy(key => key.FiledDate)
            .ThenBy(key => key.Start)
            .ThenBy(key => key.End)
            .ThenBy(key => key.Unit, StringComparer.Ordinal)
            .ThenBy(key => key.Measure)
            .ThenBy(key => key.Concept, StringComparer.Ordinal)
            .ThenBy(key => key.ConceptNamespace, StringComparer.Ordinal)
            .ThenBy(key => key.Context, StringComparer.Ordinal);

        foreach (var key in keys)
        {
            var members = directGroups[key]
                .OrderBy(row => row.Member, StringComparer.Ordinal)
                .ToArray();
            var derived = cutGroups[key];
            MarkDuplicateLegs(derived);
            var (matchingParents, parentError) = parentGroups.TryGetValue(key, out var match)
                ? match
                : ([], MissingMatchingParent);

            var directError = DirectError(members) ?? parentError;
            if (directError is not null)
            {
                MarkUnused(directError.Value);
                continue;
            }

            var parent = matchingParents[0].Fact!;
            var (directMasks, reason) =
                members.Length == 0
                    ? (Array.Empty<uint>(), (RevenueResolutionReason?)NoCompleteCover)
                    : RevenueCoverSearch.Find(
                        members.Select(row => row.Input.Fact!).ToArray(),
                        parent
                    );

            if (reason is null)
            {
                AddSchemes(members.Select(ToResolvedMember).ToArray(), directMasks);
                foreach (var leg in derived)
                    leg.Input.Reason ??= SuppressedByDirect;

                continue;
            }

            if (reason != NoCompleteCover || !derived.Any())
            {
                MarkUnused(reason.Value);
                continue;
            }

            var directMembers = members.Select(row => row.Member).ToHashSet(StringComparer.Ordinal);
            var partners = derived
                .GroupBy(leg => leg.PartnerAxis, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => FindPartnerCover(group.ToArray(), members, directMembers, parent))
                .ToArray();
            var valid = partners.Where(candidate => candidate.Error is null).ToArray();
            var uncertainty = partners
                .Select(candidate => candidate.Error)
                .FirstOrDefault(PreventsUniquenessProof);

            if (uncertainty is null && valid.Length == 1)
            {
                var chosen = valid[0];
                AddSchemes(chosen.Members, chosen.Masks, chosen.Legs[0]);
                foreach (var leg in chosen.Legs)
                {
                    if (directMembers.Contains(leg.Member))
                        leg.Input.Reason = SuppressedByDirect;
                    else
                        usedCuts.Add(leg.Input);
                }
            }
            else
            {
                var error = uncertainty ?? (valid.Length > 1 ? AmbiguousPartner : reason.Value);
                foreach (var member in members)
                    member.Input.Reason ??= error;
            }

            foreach (var candidate in partners)
            {
                foreach (var leg in candidate.Legs.Where(leg => !usedCuts.Contains(leg.Input)))
                    leg.Input.Reason ??= candidate.Error ?? uncertainty ?? AmbiguousPartner;
            }

            void MarkUnused(RevenueResolutionReason reason)
            {
                foreach (var member in members)
                    member.Input.Reason ??= reason;
                foreach (var leg in derived)
                    leg.Input.Reason ??= reason;
            }

            void AddSchemes(
                ResolvedRevenueMember[] resolved,
                IReadOnlyList<uint> masks,
                CrossCutLeg? partner = null
            )
            {
                var evidence = matchingParents.Select(p => p.Evidence!).ToArray();
                foreach (var mask in masks)
                {
                    var selected = resolved.Where((_, i) => (mask & (1u << i)) != 0).ToArray();
                    var source = selected.Any(member => member.Direct is null) ? partner : null;
                    schemes.Add(
                        new(
                            targetAxis,
                            selected,
                            evidence,
                            source?.PartnerAxis,
                            source?.PartnerFamily
                        )
                    );
                }

                usedDirect.UnionWith(members.Select(row => row.Input));
                usedParents.UnionWith(matchingParents);
            }
        }

        return new(
            schemes.ToArray(),
            Diagnostics(direct, usedDirect, OutsideTargetAxis),
            Diagnostics(cuts, usedCuts, OutsideTargetAxis),
            Diagnostics(totals, usedParents, UnusedParent)
        );
    }

    private static PartnerCover FindPartnerCover(
        CrossCutLeg[] legs,
        DirectObservation[] direct,
        HashSet<string> directMembers,
        RevenueFactEvidence parent
    )
    {
        if (legs.Length > MaxSourceLegs)
            return new(legs, [], [], SourceLegLimitExceeded);

        if (legs.Any(leg => leg.Input.Reason == DuplicateCrossCutLeg))
            return new(legs, [], [], DuplicateCrossCutLeg);

        if (legs.Any(leg => leg.Input.Reason.HasValue))
            return new(legs, [], [], InvalidSibling);

        var members = direct.Select(ToResolvedMember).ToList();
        var missing = legs.Where(leg => !directMembers.Contains(leg.Member))
            .GroupBy(leg => leg.Member, StringComparer.Ordinal);
        foreach (var group in missing)
        {
            var sources = group
                .OrderBy(leg => leg.PartnerMember, StringComparer.Ordinal)
                .Select(leg => leg.Input.Evidence!)
                .ToArray();
            var facts = sources.Select(row => row.Fact).ToArray();
            if (!RevenueCoverSearch.TrySumValue(facts, out var value))
                return new(legs, [], [], UnrepresentableDerivedValue);

            members.Add(new(group.Key, value, null, sources));
        }

        if (members.Count == direct.Length)
            return new(legs, [], [], NoCompleteCover);

        var ordered = members.OrderBy(member => member.Member, StringComparer.Ordinal).ToArray();
        var contributions = ordered
            .Select(member =>
                member.Direct is { } reported
                    ? new[] { reported.Fact }
                    : member.CrossCuts.Select(leg => leg.Fact).ToArray()
            )
            .ToArray();
        var (masks, error) = RevenueCoverSearch.Find(contributions, parent);
        return new(legs, ordered, masks, error);
    }

    private static void MarkDuplicateLegs(IEnumerable<CrossCutLeg> legs)
    {
        var duplicates = legs.GroupBy(leg => (leg.PartnerAxis, leg.Member, leg.PartnerMember))
            .Where(pair => pair.Count() > 1);
        foreach (var pair in duplicates)
        {
            foreach (var leg in pair)
                leg.Input.Reason ??= DuplicateCrossCutLeg;
        }
    }

    private static ResolvedRevenueMember ToResolvedMember(DirectObservation row) =>
        new(row.Member, row.Input.Fact!.Value, row.Input.Evidence, []);

    private static bool PreventsUniquenessProof(RevenueResolutionReason? reason) =>
        reason
            is AmbiguousCover
                or MemberLimitExceeded
                or SubsetSearchExhausted
                or CoverSearchExhausted
                or SourceLegLimitExceeded
                or UnrepresentableDerivedValue;

    private static IEnumerable<CrossCutLeg> PrepareCrossCuts(
        IEnumerable<Occurrence<CrossCutRevenueEvidence>> inputs,
        string targetAxis
    )
    {
        var targetFamily = GetFamily(targetAxis);
        return inputs
            .Select(input => PrepareCrossCut(input, targetAxis, targetFamily))
            .OfType<CrossCutLeg>();
    }

    private static CrossCutLeg? PrepareCrossCut(
        Occurrence<CrossCutRevenueEvidence> input,
        string targetAxis,
        RevenueAxisFamily? targetFamily
    )
    {
        if (!TryGetKey(input, null, out var key, out var dimensions, crossCut: true))
            return null;

        var axes = dimensions.Where(d => !IsQualifier(d)).ToArray();
        var target = axes.SingleOrDefault(d => d.Axis == targetAxis);
        if (target is null)
        {
            input.Reason ??= OutsideTargetAxis;
            return null;
        }

        var partner = axes.Length == 2 ? axes.Single(d => d.Axis != targetAxis) : null;
        var family = partner is null ? null : GetFamily(partner.Axis);
        if (partner is null || family is null || targetFamily is null || family == targetFamily)
        {
            input.Reason ??= UnsupportedCrossCutContext;
            return null;
        }

        var raw = input.Fact!.Dimensions!;
        var a = input.Evidence!.DimensionIndexA;
        var b = input.Evidence.DimensionIndexB;
        if (
            a == b
            || a < 0
            || a >= raw.Count
            || b < 0
            || b >= raw.Count
            || IsQualifier(raw[a])
            || IsQualifier(raw[b])
        )
            input.Reason ??= InvalidDimensionSelection;

        var context = ContextKey(dimensions.Where(IsQualifier));
        return new(
            input,
            key with
            {
                Context = context,
            },
            target.Member,
            partner.Axis,
            family.Value,
            partner.Member
        );
    }

    private static IEnumerable<CrossCutLeg> LinkCrossCuts(
        IEnumerable<CrossCutLeg> legs,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings
    ) =>
        legs
            .Select(leg =>
            {
                if (!TryGetFiling(leg.Input, filings, out var filing))
                    return null;

                return leg with
                {
                    Key = leg.Key with { Filing = filing },
                };
            })
            .OfType<CrossCutLeg>();

    private static RevenueAxisFamily? GetFamily(string axis) =>
        Array.FindIndex(RevenueBreakdownCore.AxisFamilies, family => family.Contains(axis)) switch
        {
            0 => RevenueAxisFamily.Segment,
            1 => RevenueAxisFamily.Geography,
            2 => RevenueAxisFamily.Product,
            _ => null,
        };

    private static RevenueEvidenceDiagnostic<T>[] Diagnostics<T>(
        IEnumerable<Occurrence<T>> inputs,
        HashSet<Occurrence<T>> used,
        RevenueResolutionReason fallback
    )
        where T : class =>
        inputs
            .Where(input => !used.Contains(input))
            .Select(input => new RevenueEvidenceDiagnostic<T>(
                input.Evidence,
                input.Reason ?? fallback
            ))
            .ToArray();
}
