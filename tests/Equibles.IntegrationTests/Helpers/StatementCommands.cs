using System.Text.RegularExpressions;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Tells a command that loads filed statements from a read of the facts whose own check looks into
/// them. It goes by the shape of the query: a statement table counts wherever a query takes rows from
/// it, in any arm of a union, derived table or subquery, except inside a condition of a query that
/// takes its rows from the facts. Such a condition is part of that read and costs no round trip.
/// </summary>
internal static partial class StatementCommands
{
    private const string Statements = "ReportedFinancialStatement";
    private const string Documents = "Document";
    private const string Facts = "FinancialFact";

    private static readonly HashSet<string> SetOperators = ["UNION", "EXCEPT", "INTERSECT"];

    private static readonly HashSet<string> AfterSources =
    [
        "WHERE",
        "GROUP",
        "ORDER",
        "HAVING",
        "LIMIT",
        "OFFSET",
        "WINDOW",
        "FETCH",
        "FOR",
    ];

    public static bool LoadsStatements(string sql) =>
        Sources(sql).Any(source => source.Table == Statements);

    /// <summary>A command that starts from the filings themselves and loads no statement.</summary>
    public static bool LoadsOnlyDocuments(string sql)
    {
        var sources = Sources(sql);
        return sources.Any(source => source is { Table: Documents, IsFirst: true })
            && sources.All(source => source.Table != Statements);
    }

    private static List<(string Table, bool IsFirst)> Sources(string sql)
    {
        var sources = new List<(string Table, bool IsFirst)>();
        Walk([.. Tokens().Matches(sql).Select(match => match.Value)], sources);
        return sources;
    }

    private static void Walk(string[] tokens, List<(string Table, bool IsFirst)> sources)
    {
        var start = 0;
        var depth = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            depth += Nesting(tokens[i]);
            if (depth != 0 || !SetOperators.Contains(tokens[i].ToUpperInvariant()))
                continue;
            WalkArm(tokens[start..i], sources);
            start = i + 1;
        }
        WalkArm(tokens[start..], sources);
    }

    // One SELECT: its tables, its derived tables, and the groups of its other clauses.
    private static void WalkArm(string[] tokens, List<(string Table, bool IsFirst)> sources)
    {
        var tables = new List<(string Table, bool IsFirst)>();
        var derived = new List<string[]>();
        var conditions = new List<string[]>();
        var inSources = false;
        var hadSources = false;
        var expectsTable = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            var word = token.ToUpperInvariant();
            if (token == "(")
            {
                var end = ClosingOf(tokens, i);
                (expectsTable ? derived : conditions).Add(tokens[(i + 1)..end]);
                expectsTable = false;
                i = end;
            }
            else if (word == "FROM" && !hadSources && !IsDistinctFrom(tokens, i))
            {
                inSources = hadSources = expectsTable = true;
            }
            else if (inSources && AfterSources.Contains(word))
            {
                inSources = expectsTable = false;
            }
            else if (inSources && (token == "," || word is "JOIN" or "LATERAL"))
            {
                expectsTable = true;
            }
            else if (expectsTable)
            {
                if (token.StartsWith('"'))
                    tables.Add((token.Trim('"'), tables.Count == 0 && derived.Count == 0));
                expectsTable = false;
            }
        }
        sources.AddRange(tables);
        foreach (var table in derived)
            Walk(table, sources);
        if (tables.Any(table => table.Table == Facts))
            return;
        foreach (var condition in conditions)
            Walk(condition, sources);
    }

    private static bool IsDistinctFrom(string[] tokens, int index) =>
        index > 0 && tokens[index - 1].Equals("DISTINCT", StringComparison.OrdinalIgnoreCase);

    private static int ClosingOf(string[] tokens, int open)
    {
        var depth = 0;
        for (var i = open; i < tokens.Length; i++)
        {
            depth += Nesting(tokens[i]);
            if (depth == 0)
                return i;
        }
        throw new InvalidOperationException("The command has an unclosed parenthesis.");
    }

    private static int Nesting(string token) =>
        token switch
        {
            "(" => 1,
            ")" => -1,
            _ => 0,
        };

    // Strings and comments are matched so that nothing inside them reads as SQL.
    [GeneratedRegex("""'(?:[^']|'')*'|"(?:[^"]|"")*"|--[^\n]*|[(),]|[A-Za-z_]\w*""")]
    private static partial Regex Tokens();
}
