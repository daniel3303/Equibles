using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

namespace Equibles.UnitTests.Sec;

using static RevenueResolutionReason;

public class RevenueBreakdownResolverTests
{
    private const string Axis = "example:BusinessAxis";
    private const string Product = "srt:ProductOrServiceAxis";
    private static readonly DateOnly Start = new(2025, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 1);

    [Fact]
    public void Resolve_SameDayFilingsAndDuplicateInputIds_PreservesEveryOccurrenceInAnyOrder()
    {
        var a = Row("A", 60m);
        var b = Row("B", 40m) with { ConceptRank = 7 };
        b = Change(b, fact => fact with { InputId = a.Fact.InputId });
        var c = Change(Row("A", 70m), fact => fact with { AccessionNumber = "filing-2" });
        var d = Change(Row("B", 30m), fact => fact with { AccessionNumber = "filing-2" });
        var extra = Change(Row("C", 100m), fact => fact with { AccessionNumber = "filing-3" });
        var total = Parent();
        var amendment = total with { Fact = total.Fact with { AccessionNumber = "filing-2" } };
        var unused = total with { Fact = total.Fact with { AccessionNumber = "filing-4" } };
        var rows = new[] { a, b, c, d, extra, extra };
        var parents = new[] { total, amendment, unused, total };

        var result = RevenueBreakdownResolver.Resolve(rows, parents);

        Assert.Collection(
            result.Schemes,
            scheme =>
            {
                Assert.Equal(new[] { a, b }, scheme.Members);
                Assert.Equal(new[] { total, total }, scheme.Parents);
            },
            scheme =>
            {
                Assert.Equal(new[] { c, d }, scheme.Members);
                Assert.Same(amendment, Assert.Single(scheme.Parents));
            }
        );
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(DuplicateMember, item.Reason));
        Assert.Equal(
            new[] { extra, extra },
            result.DirectDiagnostics.Select(item => item.Evidence)
        );
        var unusedResult = Assert.Single(result.ParentDiagnostics);
        Assert.Same(unused, unusedResult.Evidence);
        Assert.Equal(UnusedParent, unusedResult.Reason);

        var expected = JsonSerializer.Serialize(result);
        var random = new Random(429);
        Assert.Equal(
            expected,
            JsonSerializer.Serialize(
                RevenueBreakdownResolver.Resolve(rows.Reverse(), parents.Reverse())
            )
        );
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(
                expected,
                JsonSerializer.Serialize(
                    RevenueBreakdownResolver.Resolve(
                        rows.OrderBy(_ => random.Next()),
                        parents.OrderBy(_ => random.Next())
                    )
                )
            );
        }
    }

    [Fact]
    public void Resolve_ReportedIdentifierPair_LinksDocumentOnlyToAccessionOnly()
    {
        var a = Row("A", 60m);
        var b = Change(
            Row("B", 40m),
            fact => fact with { AccessionNumber = null, DocumentId = "document-1" }
        );
        var total = Parent();
        var documentOnly = total with { Fact = b.Fact with { Value = 100m, Dimensions = [] } };
        var pair = total with { Fact = total.Fact with { DocumentId = "document-1" } };

        Assert.Empty(RevenueBreakdownResolver.Resolve([a, b], [total, documentOnly]).Schemes);
        var resolved = RevenueBreakdownResolver.Resolve([a, b], [pair, documentOnly]);

        var scheme = Assert.Single(resolved.Schemes);
        Assert.Equal(new[] { a, b }, scheme.Members);
        Assert.Equal(new[] { documentOnly, pair }, scheme.Parents);
        Assert.Empty(resolved.DirectDiagnostics);
        Assert.Empty(resolved.ParentDiagnostics);
    }

    [Fact]
    public void Resolve_BlankAccessionWithKnownDocument_BlocksSibling()
    {
        var good = Change(
            Row("A", 100m),
            fact => fact with { AccessionNumber = null, DocumentId = "document-1" }
        );
        var bad = Change(
            Row("B", 1m),
            fact => fact with { AccessionNumber = " ", DocumentId = good.Fact.DocumentId }
        );
        var parent = Parent() with { Fact = good.Fact with { Dimensions = [] } };

        var result = RevenueBreakdownResolver.Resolve([good, bad], [parent]);

        Assert.Empty(result.Schemes);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.Contains(new(good, InvalidSibling), result.DirectDiagnostics);
        Assert.Contains(new(bad, InvalidFilingIdentity), result.DirectDiagnostics);
        Assert.Equal(new(parent, UnusedParent), Assert.Single(result.ParentDiagnostics));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_OperatingIncomeIdentifierPair_CannotLinkRevenue(bool useParent)
    {
        var row = Row("A", 100m);
        var total = Parent();
        total = total with
        {
            Fact = total.Fact with { AccessionNumber = null, DocumentId = "document-1" },
        };
        var signed = Change(
            Row("B", -1m),
            fact =>
                fact with
                {
                    Concept = "example:OperatingIncome",
                    Measure = RevenueBreakdownMeasure.OperatingIncome,
                    DocumentId = "document-1",
                }
        );
        var signedParent = total with { Fact = signed.Fact with { Dimensions = [] } };

        var result = useParent
            ? RevenueBreakdownResolver.Resolve([row], [total, signedParent])
            : RevenueBreakdownResolver.Resolve([row, signed], [total]);

        Assert.Empty(result.Schemes);
        Assert.Contains(new(row, MissingMatchingParent), result.DirectDiagnostics);
        Assert.Contains(new(total, UnusedParent), result.ParentDiagnostics);
        if (useParent)
            Assert.Contains(new(signedParent, UnsupportedMeasure), result.ParentDiagnostics);
        else
            Assert.Contains(new(signed, UnsupportedMeasure), result.DirectDiagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_OperatingIncomeFilingConflict_LeavesRevenueComplete(bool conflictOnDate)
    {
        var row = Change(Row("A", 100m), fact => fact with { DocumentId = "document-1" });
        var total = Parent();
        var signed = Change(
            Row("B", -1m),
            fact =>
                fact with
                {
                    Concept = "example:OperatingIncome",
                    Measure = RevenueBreakdownMeasure.OperatingIncome,
                    DocumentId = conflictOnDate ? "document-1" : "document-2",
                    FiledDate = conflictOnDate ? Filed.AddDays(1) : Filed,
                }
        );
        var signedParent = total with { Fact = signed.Fact with { Dimensions = [] } };

        var result = RevenueBreakdownResolver.Resolve([row, signed], [total, signedParent]);

        var scheme = Assert.Single(result.Schemes);
        Assert.Same(row, Assert.Single(scheme.Members));
        Assert.Same(total, Assert.Single(scheme.Parents));
        Assert.Equal(new(signed, UnsupportedMeasure), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(
            new(signedParent, UnsupportedMeasure),
            Assert.Single(result.ParentDiagnostics)
        );
    }

    [Theory]
    [InlineData("date")]
    [InlineData("document")]
    [InlineData("accession")]
    public void Resolve_LinkedFilingConflict_RejectsComponentAndKeepsIndependentFiling(string field)
    {
        var first = Change(Row("A", 100m), fact => fact with { DocumentId = "document-1" });
        var matching = new RevenueParentEvidence(
            first.Fact with
            {
                Dimensions = [],
            },
            RevenueParentScope.Consolidated
        );
        var conflicting = matching with
        {
            Fact = field switch
            {
                "date" => matching.Fact with { FiledDate = Filed.AddDays(1) },
                "document" => matching.Fact with { DocumentId = "document-2" },
                _ => matching.Fact with { AccessionNumber = "filing-2" },
            },
        };
        var independent = Change(
            Row("B", 100m),
            fact => fact with { AccessionNumber = "filing-3" }
        );
        var independentParent = matching with { Fact = independent.Fact with { Dimensions = [] } };

        var result = RevenueBreakdownResolver.Resolve(
            [first, independent],
            [matching, conflicting, independentParent]
        );

        Assert.Same(independent, Assert.Single(Assert.Single(result.Schemes).Members));
        Assert.Equal(ConflictingFilingIdentity, Assert.Single(result.DirectDiagnostics).Reason);
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.All(
            result.ParentDiagnostics,
            item => Assert.Equal(ConflictingFilingIdentity, item.Reason)
        );
    }

    [Theory]
    [InlineData("issuer", MissingMatchingParent, UnusedParent)]
    [InlineData("accession", MissingMatchingParent, UnusedParent)]
    [InlineData("document", MissingMatchingParent, UnusedParent)]
    [InlineData("id-kind", MissingMatchingParent, UnusedParent)]
    [InlineData("start", MissingMatchingParent, UnusedParent)]
    [InlineData("end", MissingMatchingParent, UnusedParent)]
    [InlineData("unit", MissingMatchingParent, UnusedParent)]
    [InlineData("concept", MissingMatchingParent, UnusedParent)]
    [InlineData("namespace", MissingMatchingParent, UnusedParent)]
    [InlineData("missing-namespace", MissingMatchingParent, UnusedParent)]
    [InlineData("measure", MissingMatchingParent, UnsupportedMeasure)]
    [InlineData("scope", MissingMatchingParent, InvalidEvidence)]
    [InlineData("precision", InvalidMatchingParent, MissingPrecision)]
    [InlineData("value", InvalidMatchingParent, NonPositiveRevenue)]
    public void Resolve_ParentVariesAcrossComparisonKeysOrIsInvalid_Rejects(
        string field,
        RevenueResolutionReason directReason,
        RevenueResolutionReason parentReason
    )
    {
        var row = Row("A", 100m);
        var parent = Parent();
        if (field == "document")
        {
            row = Change(
                row,
                fact => fact with { AccessionNumber = null, DocumentId = "document-1" }
            );
            parent = parent with { Fact = parent.Fact with { AccessionNumber = null } };
        }

        parent = parent with
        {
            Fact = field switch
            {
                "issuer" => parent.Fact with { IssuerId = "example-issuer-2" },
                "accession" => parent.Fact with { AccessionNumber = "filing-2" },
                "document" => parent.Fact with { DocumentId = "document-2" },
                "id-kind" => parent.Fact with
                {
                    AccessionNumber = null,
                    DocumentId = row.Fact.AccessionNumber,
                },
                "start" => parent.Fact with { PeriodStart = Start.AddDays(1) },
                "end" => parent.Fact with { PeriodEnd = End.AddDays(-1) },
                "unit" => parent.Fact with { Unit = "EUR" },
                "concept" => parent.Fact with { Concept = "example:Sales" },
                "namespace" => parent.Fact with { ConceptNamespace = "https://example.com/v2" },
                "missing-namespace" => parent.Fact with { ConceptNamespace = null },
                "measure" => parent.Fact with { Measure = RevenueBreakdownMeasure.OperatingIncome },
                "precision" => parent.Fact with { Decimals = null },
                "value" => parent.Fact with { Value = -100m },
                _ => parent.Fact,
            },
            Scope = field == "scope" ? RevenueParentScope.ScopedSubtotal : parent.Scope,
        };

        var result = RevenueBreakdownResolver.Resolve([row], [parent]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(row, directReason), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(new(parent, parentReason), Assert.Single(result.ParentDiagnostics));
    }

    [Fact]
    public void Resolve_DifferentRawAxesAndConcepts_KeepPartialSetsSeparate()
    {
        var total = Parent();
        var sameFamilyAxis = "us-gaap:ProductOrServiceAxis";
        var a = Row("A", 60m, Product);
        var b = Row("B", 40m, sameFamilyAxis);
        var c = Change(Row("C", 40m, Product), fact => fact with { Concept = "example:Sales" });
        var sales = total with { Fact = total.Fact with { Concept = c.Fact.Concept } };

        var result = RevenueBreakdownResolver.Resolve([a, b, c], [total, sales]);

        Assert.Empty(result.Schemes);
        Assert.Equal(3, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(NoCompleteCover, item.Reason));
    }

    [Fact]
    public void Resolve_ExactQualifierScope_IgnoresDimensionOrderAndKeepsScopesSeparate()
    {
        var us = Dimension(
            RevenueBreakdownCore.ConsolidationItemsAxis,
            RevenueBreakdownCore.OperatingSegmentsMember
        );
        var ifrs = Dimension(
            "ifrs-full:SegmentConsolidationItemsAxis",
            "ifrs-full:OperatingSegmentsMember"
        );
        var a = Row("A", 60m);
        a = Change(a, fact => fact with { Dimensions = [us, fact.Dimensions[0], ifrs] });
        a = a with { DimensionIndex = 1 };
        var b = Change(
            Row("B", 40m),
            fact => fact with { Dimensions = [fact.Dimensions[0], ifrs, us] }
        );
        var c = Change(Row("C", 100m), fact => fact with { Dimensions = [fact.Dimensions[0], us] });
        var total = Parent();
        var matching = new RevenueParentEvidence(
            total.Fact with
            {
                Dimensions = [ifrs, us],
            },
            RevenueParentScope.ScopedSubtotal
        );
        var other = matching with { Fact = matching.Fact with { Dimensions = [us] } };

        var result = RevenueBreakdownResolver.Resolve([a, b, c], [total, matching, other]);

        Assert.Equal(2, result.Schemes.Count);
        var qualified = Assert.Single(result.Schemes.Where(scheme => scheme.Members.Count == 2));
        Assert.Equal(new[] { a, b }, qualified.Members);
        Assert.Same(matching, Assert.Single(qualified.Parents));
        var separate = Assert.Single(result.Schemes.Where(scheme => scheme.Members.Count == 1));
        Assert.Same(c, Assert.Single(separate.Members));
        Assert.Same(other, Assert.Single(separate.Parents));
        Assert.Empty(result.DirectDiagnostics);
        Assert.Equal(new(total, UnusedParent), Assert.Single(result.ParentDiagnostics));

        var unresolved = RevenueBreakdownResolver.Resolve([a, b], [total, other]);
        Assert.Empty(unresolved.Schemes);
        Assert.Equal(2, unresolved.DirectDiagnostics.Count);
        Assert.All(
            unresolved.DirectDiagnostics,
            item => Assert.Equal(MissingMatchingParent, item.Reason)
        );
    }

    [Theory]
    [InlineData("Revenue", "https://example.com/taxonomy")]
    [InlineData("example:Revenue", null)]
    public void Resolve_ValidConceptNotation_Reconciles(string concept, string conceptNamespace)
    {
        var row = Change(
            Row("A", 100m),
            fact => fact with { Concept = concept, ConceptNamespace = conceptNamespace }
        );
        var parent = Parent() with { Fact = row.Fact with { Dimensions = [] } };

        var result = RevenueBreakdownResolver.Resolve([row], [parent]);

        var scheme = Assert.Single(result.Schemes);
        Assert.Same(row, Assert.Single(scheme.Members));
        Assert.Same(parent, Assert.Single(scheme.Parents));
    }

    [Theory]
    [InlineData("no-identity", InvalidFilingIdentity)]
    [InlineData("blank-document", InvalidFilingIdentity)]
    [InlineData("malformed-issuer", InvalidFilingIdentity)]
    [InlineData("missing-date", InvalidFilingIdentity)]
    [InlineData("missing-start", InvalidEvidence)]
    [InlineData("backward-span", InvalidEvidence)]
    [InlineData("unknown-context", InvalidEvidence)]
    [InlineData("null-dimension", InvalidEvidence)]
    [InlineData("invalid-qname", InvalidEvidence)]
    [InlineData("duplicate-axis", InvalidEvidence)]
    [InlineData("missing-concept", InvalidEvidence)]
    [InlineData("malformed-concept-namespace", InvalidEvidence)]
    [InlineData("unqualified-concept", InvalidEvidence)]
    [InlineData("missing-unit", InvalidEvidence)]
    [InlineData("cross-cut", UnsupportedDirectContext)]
    [InlineData("wrong-qualifier-member", UnsupportedDirectContext)]
    [InlineData("signed-measure", UnsupportedMeasure)]
    public void Resolve_MalformedOrOutOfScopeObservation_ReportsOriginalEvidence(
        string variation,
        RevenueResolutionReason reason
    )
    {
        var row = Change(
            Row("A", 100m),
            fact =>
                variation switch
                {
                    "no-identity" => fact with { AccessionNumber = null },
                    "blank-document" => fact with { DocumentId = " " },
                    "malformed-issuer" => fact with { IssuerId = "issuer\t1" },
                    "missing-date" => fact with { FiledDate = default },
                    "missing-start" => fact with { PeriodStart = null },
                    "backward-span" => fact with { PeriodStart = End.AddDays(1) },
                    "unknown-context" => fact with { Dimensions = null },
                    "null-dimension" => fact with { Dimensions = [null] },
                    "invalid-qname" => fact with { Dimensions = [Dimension("a:b:c", "example:A")] },
                    "duplicate-axis" => fact with
                    {
                        Dimensions = [fact.Dimensions[0], fact.Dimensions[0]],
                    },
                    "missing-concept" => fact with { Concept = null },
                    "malformed-concept-namespace" => fact with { ConceptNamespace = " " },
                    "unqualified-concept" => fact with
                    {
                        Concept = "Revenue",
                        ConceptNamespace = null,
                    },
                    "missing-unit" => fact with { Unit = null },
                    "cross-cut" => fact with
                    {
                        Dimensions = [fact.Dimensions[0], Dimension(Product, "example:Service")],
                    },
                    "wrong-qualifier-member" => fact with
                    {
                        Dimensions =
                        [
                            fact.Dimensions[0],
                            Dimension(
                                RevenueBreakdownCore.ConsolidationItemsAxis,
                                "ifrs-full:OperatingSegmentsMember"
                            ),
                        ],
                    },
                    _ => fact with
                    {
                        Measure = RevenueBreakdownMeasure.OperatingIncome,
                        Value = -100m,
                    },
                }
        );

        var result = RevenueBreakdownResolver.Resolve([row], [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(row, reason), Assert.Single(result.DirectDiagnostics));
    }

    [Theory]
    [InlineData("member", DuplicateMember, DuplicateMember)]
    [InlineData("negative", InvalidSibling, NonPositiveRevenue)]
    [InlineData("precision", InvalidSibling, MissingPrecision)]
    [InlineData("selection", InvalidSibling, InvalidDimensionSelection)]
    [InlineData("filing", InvalidSibling, InvalidFilingIdentity)]
    [InlineData("id", InvalidSibling, InvalidEvidence)]
    public void Resolve_BadKnownSibling_CannotLeaveAnApparentlyCompleteSubset(
        string variation,
        RevenueResolutionReason goodReason,
        RevenueResolutionReason badReason
    )
    {
        var good = Row("A", 100m);
        var bad = Row("B", 1m);
        bad = variation switch
        {
            "member" => Change(bad, fact => fact with { Dimensions = good.Fact.Dimensions }),
            "negative" => Change(bad, fact => fact with { Value = -1m }),
            "precision" => Change(bad, fact => fact with { Decimals = null }),
            "selection" => bad with { DimensionIndex = 40 },
            "filing" => Change(bad, fact => fact with { DocumentId = " " }),
            _ => Change(bad, fact => fact with { InputId = "" }),
        };

        var result = RevenueBreakdownResolver.Resolve([bad, good], [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.Contains(new(good, goodReason), result.DirectDiagnostics);
        Assert.Contains(new(bad, badReason), result.DirectDiagnostics);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("example:invalid QName", false)]
    [InlineData("example:invalid QName", true)]
    public void Resolve_MalformedSelectedMember_BlocksOnlyItsExactGroup(string member, bool reverse)
    {
        var qualifier = Dimension(
            RevenueBreakdownCore.ConsolidationItemsAxis,
            RevenueBreakdownCore.OperatingSegmentsMember
        );
        var good = Change(
            Row("A", 100m),
            fact => fact with { Dimensions = [fact.Dimensions[0], qualifier] }
        );
        var bad = Change(
            Row("B", 1m),
            fact => fact with { Dimensions = [qualifier, Dimension(Axis, member)] }
        );
        bad = bad with { DimensionIndex = 1 };
        var otherAxis = Change(
            Row("C", 100m, Product),
            fact => fact with { Dimensions = [fact.Dimensions[0], qualifier] }
        );
        var otherScope = Row("D", 100m);
        var otherFiling = Change(good, fact => fact with { AccessionNumber = "filing-2" });
        var total = Parent();
        var scoped = new RevenueParentEvidence(
            total.Fact with
            {
                Dimensions = [qualifier],
            },
            RevenueParentScope.ScopedSubtotal
        );
        var otherTotal = scoped with { Fact = scoped.Fact with { AccessionNumber = "filing-2" } };
        var rows = new[] { good, bad, otherAxis, otherScope, otherFiling };

        var result = RevenueBreakdownResolver.Resolve(
            reverse ? rows.Reverse() : rows,
            [total, scoped, otherTotal]
        );

        var resolved = result.Schemes.Select(scheme => Assert.Single(scheme.Members)).ToArray();
        Assert.Equal(3, resolved.Length);
        Assert.Contains(otherAxis, resolved);
        Assert.Contains(otherScope, resolved);
        Assert.Contains(otherFiling, resolved);
        Assert.Equal(2, result.DirectDiagnostics.Count);
        Assert.Contains(new(good, InvalidSibling), result.DirectDiagnostics);
        Assert.Contains(new(bad, InvalidEvidence), result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Theory]
    [InlineData("axis")]
    [InlineData("repeated-axis")]
    [InlineData("residual")]
    public void Resolve_MalformedMemberWithUnusableContext_DoesNotBlockKnownGroup(string field)
    {
        var good = Row("A", 100m);
        var residual = Dimension(RevenueBreakdownCore.ConsolidationItemsAxis, "invalid member");
        ParsedXbrlDimension[] dimensions = field switch
        {
            "axis" => [Dimension("invalid axis", "")],
            "repeated-axis" => [Dimension(Axis, ""), Dimension(Axis, "example:B")],
            _ => [Dimension(Axis, ""), residual],
        };
        var bad = Change(Row("B", 1m), fact => fact with { Dimensions = dimensions });

        var result = RevenueBreakdownResolver.Resolve([good, bad], [Parent()]);

        Assert.Same(good, Assert.Single(Assert.Single(result.Schemes).Members));
        Assert.Equal(new(bad, InvalidEvidence), Assert.Single(result.DirectDiagnostics));
    }

    [Fact]
    public void Resolve_NullOccurrencesAndMalformedParent_AreCounted()
    {
        var row = Row("A", 100m);
        var malformed = Parent() with { Fact = Parent().Fact with { Dimensions = null } };

        var result = RevenueBreakdownResolver.Resolve([row, null, null], [null, malformed]);

        Assert.Empty(result.Schemes);
        Assert.Equal(3, result.DirectDiagnostics.Count);
        Assert.Equal(2, result.DirectDiagnostics.Count(item => item.Evidence is null));
        Assert.Contains(new(row, MissingMatchingParent), result.DirectDiagnostics);
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.All(result.ParentDiagnostics, item => Assert.Equal(InvalidEvidence, item.Reason));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Resolve_ParentValuesOrPrecisionsDisagree_DoesNotPickOne(bool changeValue)
    {
        var total = Parent(100m, 0);
        var alternative = total with
        {
            Fact = changeValue
                ? total.Fact with
                {
                    Value = 100.1m,
                }
                : total.Fact with
                {
                    Decimals = 1,
                },
        };

        var result = RevenueBreakdownResolver.Resolve([Row("A", 100m)], [alternative, total]);

        Assert.Empty(result.Schemes);
        Assert.Equal(ConflictingParents, Assert.Single(result.DirectDiagnostics).Reason);
        Assert.Equal(2, result.ParentDiagnostics.Count);
        Assert.All(result.ParentDiagnostics, item => Assert.Equal(ConflictingParents, item.Reason));
    }

    [Theory]
    [InlineData("100.5", 0, int.MaxValue, true)]
    [InlineData("100.50000000000000000000000001", -2, -2, false)]
    [InlineData("100.2", 1, 1, false)]
    [InlineData("100.1", 1, 1, true)]
    [InlineData("100.00000000000000000000000001", int.MaxValue, int.MaxValue, false)]
    [InlineData("100", int.MaxValue, int.MaxValue, true)]
    public void Resolve_RequiresBothRelativeToleranceAndCombinedPrecision(
        string value,
        int memberDecimals,
        int parentDecimals,
        bool resolves
    )
    {
        var amount = decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        var row = Row("A", amount, decimals: memberDecimals);

        var result = RevenueBreakdownResolver.Resolve([row], [Parent(100m, parentDecimals)]);

        if (resolves)
        {
            Assert.Same(row, Assert.Single(Assert.Single(result.Schemes).Members));
            Assert.Empty(result.DirectDiagnostics);
        }
        else
        {
            Assert.Empty(result.Schemes);
            Assert.Equal(NoCompleteCover, Assert.Single(result.DirectDiagnostics).Reason);
        }
    }

    [Fact]
    public void Resolve_CoarseDecimalsAndHugeSums_DoNotOverflowOrAlterReportedValues()
    {
        var huge = Row("A", decimal.MaxValue, decimals: int.MinValue);
        var more = Row("B", decimal.MaxValue, decimals: int.MinValue);
        var fail = Row("C", decimal.MinValue);

        var result = RevenueBreakdownResolver.Resolve(
            [huge, more],
            [Parent(decimal.MaxValue, int.MaxValue)]
        );

        Assert.Equal(2, result.Schemes.Count);
        Assert.Same(huge, Assert.Single(result.Schemes[0].Members));
        Assert.Same(more, Assert.Single(result.Schemes[1].Members));
        Assert.Equal(
            NonPositiveRevenue,
            Assert.Single(RevenueBreakdownResolver.Resolve([fail], []).DirectDiagnostics).Reason
        );
        Assert.Single(
            RevenueBreakdownResolver
                .Resolve(
                    [Row("A", decimal.MaxValue - 1, decimals: int.MinValue)],
                    [Parent(decimal.MaxValue)]
                )
                .Schemes
        );
    }

    [Fact]
    public void Resolve_SubDecimalRoundingBounds_CombineAtTheSmallestReportedDifference()
    {
        var tiny = 0.0000000000000000000000000001m;
        var a = Row("A", tiny * 10_000, decimals: 29);
        var rest = Enumerable
            .Range(0, 9)
            .Select(i => Row($"B{i:00}", tiny, decimals: 29))
            .ToArray();
        var last = Row("C", tiny, decimals: 28);
        var parent = Parent(tiny * 10_011);

        var result = RevenueBreakdownResolver.Resolve([a, .. rest, last], [parent]);
        var insufficientBounds = RevenueBreakdownResolver.Resolve(
            [a, .. rest, Change(last, fact => fact with { Decimals = int.MaxValue })],
            [parent]
        );

        Assert.Equal(11, Assert.Single(result.Schemes).Members.Count);
        Assert.Empty(insufficientBounds.Schemes);
        Assert.Equal(11, insufficientBounds.DirectDiagnostics.Count);
        Assert.All(
            insufficientBounds.DirectDiagnostics,
            item => Assert.Equal(NoCompleteCover, item.Reason)
        );
    }

    [Fact]
    public void Resolve_UniqueCoverWithIndependentSchemes_IncludesSameParentInEach()
    {
        var a = Row("A", 65m);
        var b = Row("B", 35m);
        var c = Row("C", 80m);
        var d = Row("D", 20m);
        var parent = Parent();

        var result = RevenueBreakdownResolver.Resolve([d, b, c, a], [parent]);

        Assert.Equal(2, result.Schemes.Count);
        Assert.Equal(new[] { a, b }, result.Schemes[0].Members);
        Assert.Equal(new[] { c, d }, result.Schemes[1].Members);
        Assert.All(result.Schemes, scheme => Assert.Same(parent, Assert.Single(scheme.Parents)));
        Assert.Empty(result.DirectDiagnostics);
        Assert.Empty(result.ParentDiagnostics);
    }

    [Fact]
    public void Resolve_ReportedZeroMember_RetainsItInTheCompleteScheme()
    {
        var a = Row("A", 100m);
        var b = Row("B", 0m);

        var result = RevenueBreakdownResolver.Resolve([b, a], [Parent()]);

        Assert.Equal(new[] { a, b }, Assert.Single(result.Schemes).Members);
        Assert.Empty(result.DirectDiagnostics);
    }

    [Fact]
    public void Resolve_ReportedZeroCanJoinEitherScheme_ReportsAmbiguousCover()
    {
        DimensionalRevenueEvidence[] rows =
        [
            Row("A", 65m),
            Row("B", 35m),
            Row("C", 80m),
            Row("D", 20m),
            Row("E", 0m),
        ];

        var result = RevenueBreakdownResolver.Resolve(rows, [Parent()]);

        Assert.Empty(result.Schemes);
        Assert.Equal(rows.Length, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(AmbiguousCover, item.Reason));
    }

    [Fact]
    public void Resolve_ZeroParentAndZeroMember_RejectsTheParent()
    {
        var row = Row("A", 0m);
        var total = Parent(0m);

        var result = RevenueBreakdownResolver.Resolve([row], [total]);

        Assert.Empty(result.Schemes);
        Assert.Equal(new(row, InvalidMatchingParent), Assert.Single(result.DirectDiagnostics));
        Assert.Equal(new(total, NonPositiveRevenue), Assert.Single(result.ParentDiagnostics));
    }

    [Fact]
    public void Resolve_MoreThanOneValidCover_DoesNotPreferSmallerResidual()
    {
        var rows = new[] { Row("A", 60m), Row("B", 40m), Row("C", 59.9m), Row("D", 40.1m) };

        var result = RevenueBreakdownResolver.Resolve(rows, [Parent(100m, 0)]);

        Assert.Empty(result.Schemes);
        Assert.Equal(4, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(AmbiguousCover, item.Reason));
    }

    [Fact]
    public void Resolve_ValidSubsetWithLeftoverMember_RequiresCoverOfAllMembers()
    {
        var rows = new[] { Row("A", 100m), Row("B", 0.1m) };

        var exact = RevenueBreakdownResolver.Resolve(rows, [Parent()]);
        var rounded = RevenueBreakdownResolver.Resolve(rows, [Parent(100m, 0)]);

        Assert.Empty(exact.Schemes);
        Assert.Equal(2, exact.DirectDiagnostics.Count);
        Assert.All(exact.DirectDiagnostics, item => Assert.Equal(NoCompleteCover, item.Reason));
        Assert.Equal(rows, Assert.Single(rounded.Schemes).Members);
        Assert.Empty(rounded.DirectDiagnostics);
    }

    [Theory]
    [InlineData(32, 1, 32, MemberLimitExceeded)]
    [InlineData(16, 1, 8, SubsetSearchExhausted)]
    [InlineData(25, 2, 25, SubsetSearchExhausted)]
    [InlineData(15, 1, 2, CoverSearchExhausted)]
    public void Resolve_SearchLimit_FailsClosedForThatGroupOnly(
        int count,
        int value,
        int total,
        RevenueResolutionReason reason
    )
    {
        var large = Enumerable.Range(0, count).Select(i => Row($"M{i:00}", value)).ToArray();
        var independent = Change(Row("A", total), fact => fact with { Unit = "EUR" });
        var parent = Parent(total);
        var other = parent with { Fact = parent.Fact with { Unit = "EUR" } };

        var result = RevenueBreakdownResolver.Resolve([.. large, independent], [parent, other]);

        Assert.Same(independent, Assert.Single(Assert.Single(result.Schemes).Members));
        Assert.Equal(count, result.DirectDiagnostics.Count);
        Assert.All(result.DirectDiagnostics, item => Assert.Equal(reason, item.Reason));
        Assert.Equal(new(parent, UnusedParent), Assert.Single(result.ParentDiagnostics));
    }

    private static ParsedXbrlDimension Dimension(string axis, string member) =>
        new() { Axis = axis, Member = member };

    private static DimensionalRevenueEvidence Row(
        string member,
        decimal value,
        string axis = Axis,
        int? decimals = int.MaxValue
    ) =>
        new(
            Fact(member, value, decimals) with
            {
                Dimensions = [Dimension(axis, $"example:{member}")],
            }
        );

    private static RevenueParentEvidence Parent(
        decimal value = 100m,
        int? decimals = int.MaxValue
    ) => new(Fact("total", value, decimals), RevenueParentScope.Consolidated);

    private static RevenueFactEvidence Fact(string id, decimal value, int? decimals) =>
        new(
            id,
            "example-issuer",
            "example:Revenue",
            RevenueBreakdownMeasure.Revenue,
            [],
            "USD",
            value,
            End,
            Filed,
            AccessionNumber: "filing-1",
            ConceptNamespace: "https://example.com/taxonomy",
            PeriodStart: Start,
            Decimals: decimals
        );

    private static DimensionalRevenueEvidence Change(
        DimensionalRevenueEvidence row,
        Func<RevenueFactEvidence, RevenueFactEvidence> change
    ) => row with { Fact = change(row.Fact) };
}
