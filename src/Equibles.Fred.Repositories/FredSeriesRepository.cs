using Equibles.Data;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredSeriesRepository : BaseRepository<FredSeries>
{
    public FredSeriesRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FredSeries> GetBySeriesId(string seriesId)
    {
        var canonical = seriesId?.Trim().ToUpperInvariant();
        var exact = GetAll().Where(s => s.SeriesId == canonical);
        var alias = FredSeriesSearchAliases.Single(seriesId);
        return alias == null ? exact : Resolve(exact, [alias]);
    }

    // A verified name is a constraint even during a partial import. Falling through on an absent
    // target can turn €STR into every InterestRates row or core CPI into another country's CPI.
    private IQueryable<FredSeries> Resolve(IQueryable<FredSeries> exact, string[] ids) =>
        ids.Length == 0
            ? exact
            : exact.Concat(GetAll().Where(s => ids.Contains(s.SeriesId) && !exact.Any()));

    public IQueryable<FredSeries> GetByCategory(FredSeriesCategory category)
    {
        return GetAll().Where(s => s.Category == category);
    }

    // FRED's own series whose release is scheduled on the date at the given importance or above.
    public IQueryable<FredSeries> GetReleasingOn(
        DateOnly date,
        FredReleaseImportance minimumImportance
    )
    {
        return GetAll()
            .Where(s =>
                s.Source == IndicatorSource.Fred
                && s.FredRelease.Importance >= minimumImportance
                && s.FredRelease.ReleaseDates.Any(d => d.Date == date)
            );
    }

    public IQueryable<FredSeries> Search(string query)
    {
        var tokens = SearchTerms.Tokenize(query);
        if (tokens.Count == 0)
            return string.IsNullOrWhiteSpace(query) ? GetAll() : GetAll().Where(_ => false);

        var canonical = query.Trim().ToUpperInvariant();
        var exact = GetAll().Where(s => s.SeriesId == canonical);
        var targets = FredSeriesSearchAliases.Search(query, out var excluded);
        if (targets != null)
            return Resolve(exact, targets);

        // Substrings such as 1 in 10-Year and 2 in U2 can satisfy even the strict predicate.
        // Narrow both textual tiers, leaving exact identifiers and unrelated series alone.
        var candidates = GetAll();
        if (excluded.Length > 0)
            candidates = candidates.Where(s => !excluded.Contains(s.SeriesId));
        var matches = candidates;
        var anyTokenMatches = candidates.Where(_ => false);
        foreach (var token in tokens)
        {
            var matchedCategories = MatchCategories(token);
            matches = matches.Where(s =>
                s.SeriesId.ToLower().Contains(token)
                || s.Title.ToLower().Contains(token)
                || matchedCategories.Contains(s.Category)
            );
            anyTokenMatches = anyTokenMatches.Concat(
                candidates.Where(s =>
                    s.SeriesId.ToLower().Contains(token)
                    || s.Title.ToLower().Contains(token)
                    || matchedCategories.Contains(s.Category)
                )
            );
        }

        var text = SearchTerms.WithSparseAnyTokenFallback(matches, anyTokenMatches);
        return exact.Concat(text.Where(_ => !exact.Any()));
    }

    // A category matches when its name contains the query ("inflation" -> Inflation,
    // "rates" -> InterestRates/ExchangeRates) or the query contains the name
    // ("unemployment" contains "employment" -> Employment). Both sides are reduced
    // to lowercase alphanumerics so "interest rates" still matches InterestRates.
    private static List<FredSeriesCategory> MatchCategories(string lowerQuery)
    {
        var normalizedQuery = NormalizeForCategoryMatch(lowerQuery);
        if (normalizedQuery.Length == 0)
            return [];

        return Enum.GetValues<FredSeriesCategory>()
            .Where(c =>
            {
                var name = NormalizeForCategoryMatch(c.ToString().ToLower());
                return name.Contains(normalizedQuery) || normalizedQuery.Contains(name);
            })
            .ToList();
    }

    private static string NormalizeForCategoryMatch(string text) =>
        new(text.Where(char.IsLetterOrDigit).ToArray());
}
