using System.Linq.Expressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

internal static class FinancialFactStorage
{
    internal static readonly Expression<Func<FinancialFact, object>> ConflictKey = fact => new
    {
        fact.EquityIssuerId,
        fact.FinancialConceptId,
        fact.Unit,
        fact.PeriodStart,
        fact.PeriodEnd,
        fact.AccessionNumber,
        fact.DimensionsKey,
    };

    // A refusal from another source or another copy can already occupy the rule's key.
    internal static UpsertCommandBuilder<FinancialFactRefusal> InsertRefusals(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<FinancialFactRefusal> rows
    ) =>
        dbContext
            .Set<FinancialFactRefusal>()
            .UpsertRange(rows)
            .On(row => new
            {
                row.EquityIssuerId,
                row.FinancialConceptId,
                row.Unit,
                row.PeriodStart,
                row.PeriodEnd,
                row.AccessionNumber,
                row.DimensionsKey,
                row.Rule,
            })
            .NoUpdate();

    internal static Task<int> PublishEsef(
        UpsertCommandBuilder<FinancialFact> upsert,
        bool fillOnly,
        bool refreshFiscalIdentity,
        bool refreshStructuredRows,
        CancellationToken cancellationToken
    )
    {
        if (!fillOnly)
            return upsert
                .WhenMatched(
                    (existing, incoming) =>
                        new FinancialFact
                        {
                            Value = incoming.Value,
                            Decimals = incoming.Decimals,
                            FiscalYear = incoming.FiscalYear,
                            FiscalPeriod = incoming.FiscalPeriod,
                            FiledDate = incoming.FiledDate,
                            DocumentId = incoming.DocumentId,
                            PeriodType =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.PeriodType
                                    : existing.PeriodType,
                            Frame =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.Frame
                                    : existing.Frame,
                            Source =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.Source
                                    : existing.Source,
                        }
                )
                .UpdateIf(refreshStructuredRows ? MatchStructuredOrStatement : MatchStatement)
                .RunAsync(cancellationToken);

        if (!refreshFiscalIdentity)
            return upsert
                .WhenMatched(
                    (existing, incoming) =>
                        new FinancialFact
                        {
                            Value =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.Value
                                    : existing.Value,
                            Decimals = incoming.Decimals,
                            FiscalYear =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.FiscalYear
                                    : existing.FiscalYear,
                            FiscalPeriod =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.FiscalPeriod
                                    : existing.FiscalPeriod,
                            FiledDate =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.FiledDate
                                    : existing.FiledDate,
                            PeriodType =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.PeriodType
                                    : existing.PeriodType,
                            Frame =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.Frame
                                    : existing.Frame,
                            Source =
                                existing.Source == FinancialFactSource.ReportedStatement
                                    ? incoming.Source
                                    : existing.Source,
                        }
                )
                .UpdateIf(MatchSameValueOrStatement)
                .RunAsync(cancellationToken);

        return upsert
            .WhenMatched(
                (existing, incoming) =>
                    new FinancialFact
                    {
                        Value =
                            existing.Source == FinancialFactSource.ReportedStatement
                                ? incoming.Value
                                : existing.Value,
                        Decimals =
                            existing.Source == FinancialFactSource.ReportedStatement
                            || existing.Value == incoming.Value
                                ? incoming.Decimals
                                : existing.Decimals,
                        FiscalYear = incoming.FiscalYear,
                        FiscalPeriod = incoming.FiscalPeriod,
                        FiledDate =
                            existing.Source == FinancialFactSource.ReportedStatement
                                ? incoming.FiledDate
                                : existing.FiledDate,
                        PeriodType =
                            existing.Source == FinancialFactSource.ReportedStatement
                                ? incoming.PeriodType
                                : existing.PeriodType,
                        Frame =
                            existing.Source == FinancialFactSource.ReportedStatement
                                ? incoming.Frame
                                : existing.Frame,
                        Source =
                            existing.Source == FinancialFactSource.ReportedStatement
                                ? incoming.Source
                                : existing.Source,
                    }
            )
            .UpdateIf(MatchStructuredOrStatement)
            .RunAsync(cancellationToken);
    }

    // Only a statement fill linked to this report can give its slot to the structured fact.
    private static readonly Expression<Func<FinancialFact, FinancialFact, bool>> MatchStatement = (
        existing,
        incoming
    ) =>
        existing.Form == incoming.Form
        && existing.Source == FinancialFactSource.ReportedStatement
        && incoming.DocumentId != null
        && existing.DocumentId == incoming.DocumentId;

    private static readonly Expression<
        Func<FinancialFact, FinancialFact, bool>
    > MatchStructuredOrStatement = (existing, incoming) =>
        existing.Form == incoming.Form
        && (
            existing.Source == FinancialFactSource.ReportedStatement
                && incoming.DocumentId != null
                && existing.DocumentId == incoming.DocumentId
            || (
                existing.Source == FinancialFactSource.FilingXbrl
                || existing.Source == FinancialFactSource.CompanyFacts
            ) && (existing.DocumentId == incoming.DocumentId || existing.DocumentId == null)
        );

    private static readonly Expression<
        Func<FinancialFact, FinancialFact, bool>
    > MatchSameValueOrStatement = (existing, incoming) =>
        existing.Form == incoming.Form
        && (
            existing.Source == FinancialFactSource.ReportedStatement
                && incoming.DocumentId != null
                && existing.DocumentId == incoming.DocumentId
            || (
                existing.Source == FinancialFactSource.FilingXbrl
                || existing.Source == FinancialFactSource.CompanyFacts
            )
                && (existing.DocumentId == incoming.DocumentId || existing.DocumentId == null)
                && existing.Value == incoming.Value
                && (existing.Decimals == null || existing.Decimals != incoming.Decimals)
        );
}
