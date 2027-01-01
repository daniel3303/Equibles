using System.Linq.Expressions;
using Equibles.EquityMarkets.Data.Models;
using Npgsql;
using NpgsqlTypes;

namespace Equibles.EquityMarkets.Repositories;

// One stored column of FirdsInstrumentRecord: its quoted name, and its values across a batch as one array parameter.
internal sealed class FirdsInstrumentColumn
{
    private readonly Func<IReadOnlyCollection<FirdsInstrumentRecord>, Array> _values;
    private readonly NpgsqlDbType _type;

    private FirdsInstrumentColumn(
        string name,
        NpgsqlDbType type,
        Func<IReadOnlyCollection<FirdsInstrumentRecord>, Array> values
    )
    {
        Name = name;
        _type = type;
        _values = values;
    }

    public string Name { get; }

    public string Quoted => "\"" + Name + "\"";

    public string ParameterName => "@" + Name;

    // The name comes from the property itself, so a column can never carry another property's values.
    public static FirdsInstrumentColumn Of<T>(
        Expression<Func<FirdsInstrumentRecord, T>> property,
        NpgsqlDbType type
    )
    {
        var read = property.Compile();
        return new(
            ((MemberExpression)property.Body).Member.Name,
            type,
            rows => rows.Select(read).ToArray()
        );
    }

    public NpgsqlParameter Parameter(IReadOnlyCollection<FirdsInstrumentRecord> rows) =>
        new(ParameterName, NpgsqlDbType.Array | _type) { Value = _values(rows) };
}
