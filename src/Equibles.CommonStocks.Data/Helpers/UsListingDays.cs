using System.Linq.Expressions;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>The days a stored history can be one US listing's own. A null end is open.</summary>
public sealed record UsListingDays(DateOnly? From, DateOnly? Through)
{
    public static readonly UsListingDays Open = new(null, null);

    /// <summary>The days of the company's other US listings under the same ticker.</summary>
    public IReadOnlyList<UsListingDays> Siblings { get; init; } = [];

    /// <summary>Whether a date places either end.</summary>
    public bool Bounded => From != null || Through != null;

    public bool Holds(DateOnly day) => !(day < From) && !(day > Through);

    /// <summary>
    /// Whether a row that names only the company, the ticker and the day is this listing's: the day is its own and no
    /// sibling's. A day two of them could have held, or none, is nobody's.
    /// </summary>
    public bool HoldsAlone(DateOnly day) =>
        Holds(day) && !Siblings.Any(sibling => sibling.Holds(day));

    /// <summary>The rows of <see cref="Holds"/>, for rows stored under the listing itself.</summary>
    public IQueryable<T> Own<T>(IQueryable<T> rows, Expression<Func<T, DateOnly>> day)
    {
        if (From is { } from)
            rows = rows.Where(Compare(day, ExpressionType.GreaterThanOrEqual, from));
        if (Through is { } through)
            rows = rows.Where(Compare(day, ExpressionType.LessThanOrEqual, through));
        return rows;
    }

    /// <summary>The rows of <see cref="HoldsAlone"/>, for rows that name the listing only by its ticker.</summary>
    public IQueryable<T> OwnAlone<T>(IQueryable<T> rows, Expression<Func<T, DateOnly>> day)
    {
        rows = Own(rows, day);
        foreach (var sibling in Siblings)
        {
            var before = sibling.From is { } from
                ? Compare(day, ExpressionType.LessThan, from)
                : null;
            var after = sibling.Through is { } through
                ? Compare(day, ExpressionType.GreaterThan, through)
                : null;
            rows = rows.Where(
                before != null && after != null
                    ? Expression.Lambda<Func<T, bool>>(
                        Expression.OrElse(before.Body, after.Body),
                        day.Parameters
                    )
                    : before ?? after ?? (_ => false)
            );
        }
        return rows;
    }

    // The bound is read from a closure, so a query takes it as a parameter and its plan is reused.
    private static Expression<Func<T, bool>> Compare<T>(
        Expression<Func<T, DateOnly>> day,
        ExpressionType comparison,
        DateOnly bound
    )
    {
        Expression<Func<DateOnly>> parameter = () => bound;
        return Expression.Lambda<Func<T, bool>>(
            Expression.MakeBinary(comparison, day.Body, parameter.Body),
            day.Parameters
        );
    }
}
