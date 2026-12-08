using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories.Extensions;

/// <summary>
/// The search and filters every reader of crowdfunding and Form D notices applies (portal, REST
/// and MCP), so the surfaces return the same rows for the same request.
/// </summary>
public static class OfferingNoticeQueryExtensions
{
    public static IQueryable<CrowdfundingOffering> Matching(
        this IQueryable<CrowdfundingOffering> query,
        CrowdfundingOfferingFilter filter
    )
    {
        if (filter == null)
            return query;

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            // An all-digit search is a CIK or a number in the name ("1606 Corp"), so it tries both.
            var cik = CikNormalizer.Canonicalize(filter.Search);
            foreach (var pattern in WordPatterns(filter.Search))
            {
                query =
                    cik == null
                        ? query.Where(o =>
                            EF.Functions.ILike(o.IssuerName, pattern, LikePattern.EscapeChar)
                        )
                        : query.Where(o =>
                            o.FilerCik == cik
                            || EF.Functions.ILike(o.IssuerName, pattern, LikePattern.EscapeChar)
                        );
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.FundingPortal))
        {
            var portalCik = CikNormalizer.Canonicalize(filter.FundingPortal);
            foreach (var pattern in WordPatterns(filter.FundingPortal))
            {
                query =
                    portalCik == null
                        ? query.Where(o =>
                            EF.Functions.ILike(o.IntermediaryName, pattern, LikePattern.EscapeChar)
                        )
                        : query.Where(o =>
                            o.IntermediaryCik == portalCik
                            || EF.Functions.ILike(
                                o.IntermediaryName,
                                pattern,
                                LikePattern.EscapeChar
                            )
                        );
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.SecurityType))
        {
            var securityType = LikePattern.Escape(filter.SecurityType.Trim());
            query = query.Where(o =>
                EF.Functions.ILike(o.SecurityType, securityType, LikePattern.EscapeChar)
            );
        }

        if (!string.IsNullOrWhiteSpace(filter.State))
        {
            var state = LikePattern.Escape(filter.State.Trim());
            query = query.Where(o =>
                EF.Functions.ILike(o.StateOrCountry, state, LikePattern.EscapeChar)
            );
        }

        if (filter.MinTargetAmount is { } min)
            query = query.Where(o => o.TargetAmount >= min);
        if (filter.MaxTargetAmount is { } max)
            query = query.Where(o => o.TargetAmount <= max);
        if (filter.FiledFrom is { } from)
            query = query.Where(o => o.FilingDate >= from);
        if (filter.FiledTo is { } to)
            query = query.Where(o => o.FilingDate <= to);

        return query;
    }

    public static IQueryable<FormDFiling> Matching(
        this IQueryable<FormDFiling> query,
        FormDOfferingFilter filter
    )
    {
        if (filter == null)
            return query;

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var cik = CikNormalizer.Canonicalize(filter.Search);
            foreach (var pattern in WordPatterns(filter.Search))
            {
                query =
                    cik == null
                        ? query.Where(f =>
                            EF.Functions.ILike(f.EntityName, pattern, LikePattern.EscapeChar)
                        )
                        : query.Where(f =>
                            f.FilerCik == cik
                            || EF.Functions.ILike(f.EntityName, pattern, LikePattern.EscapeChar)
                        );
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.IndustryGroup))
        {
            var industryGroup = LikePattern.Escape(filter.IndustryGroup.Trim());
            query = query.Where(f =>
                EF.Functions.ILike(f.IndustryGroup, industryGroup, LikePattern.EscapeChar)
            );
        }

        if (filter.FiledFrom is { } from)
            query = query.Where(f => f.FilingDate >= from);
        if (filter.FiledTo is { } to)
            query = query.Where(f => f.FilingDate <= to);

        return query;
    }

    private static IEnumerable<string> WordPatterns(string text) =>
        SearchTerms.Tokenize(text).Select(LikePattern.Contains);
}
