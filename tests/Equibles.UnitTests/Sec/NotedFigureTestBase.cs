using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Microsoft.Extensions.Logging;

namespace Equibles.UnitTests.Sec;

/// <summary>Made-up companies with holes in their facts, and a made-up host that holds figures for them.</summary>
public abstract class NotedFigureTestBase : FactCalculationTestBase
{
    protected const string Note = "Two pages of the filing give this amount differently.";
    protected const string CardNote = "One amount is not settled.";
    protected const string Basis = "Unsettled";
    protected const string Marker = "(unsettled)";

    protected readonly FinancialConcept OperatingCashFlow = Concept(
        "NetCashProvidedByUsedInOperatingActivities"
    );
    protected readonly FinancialConcept Assets = Concept("Assets");
    protected readonly FinancialConcept Liabilities = Concept("Liabilities");

    /// <summary>
    /// 2022 to 2024 of a company that reports years only: 2024 has no net income and no operating cash flow.
    /// </summary>
    protected EquityIssuer YearlyCompany(string ticker = "ACME")
    {
        var issuer = Issuer(ticker);
        foreach (var year in new[] { 2022, 2023, 2024 })
        {
            YearOf(issuer, Revenue, year, 500m + year - 2022);
            Balance(issuer, Assets, year, 900m);
            if (year == 2024)
                continue;
            YearOf(issuer, NetIncome, year, 50m);
            YearOf(issuer, OperatingCashFlow, year, 60m);
            Balance(issuer, Liabilities, year, 400m);
        }
        return issuer;
    }

    protected FinancialFact YearOf(
        EquityIssuer issuer,
        FinancialConcept concept,
        int year,
        decimal millions
    ) =>
        Fact(
            issuer,
            concept,
            millions,
            $"{year}-01-01",
            $"{year}-12-31",
            SecFiscalPeriod.FullYear,
            $"{year + 1}-02-14",
            DocumentType.TenK
        );

    protected FinancialFact Balance(
        EquityIssuer issuer,
        FinancialConcept concept,
        int year,
        decimal millions
    )
    {
        var fact = Fact(
            issuer,
            concept,
            millions,
            $"{year}-12-31",
            $"{year}-12-31",
            SecFiscalPeriod.FullYear,
            $"{year + 1}-02-14",
            DocumentType.TenK
        );
        fact.PeriodType = FactPeriodType.Instant;
        return fact;
    }

    /// <summary>A figure the host holds: 2024, from the annual report, unless told otherwise.</summary>
    protected static NotedFigure Noted(
        FinancialConcept concept,
        decimal millions = 77m,
        SecFiscalPeriod period = SecFiscalPeriod.FullYear,
        string start = "2024-01-01",
        string end = "2024-12-31"
    ) =>
        new()
        {
            Concept = new FinancialConceptAliases.ConceptRef(concept.Taxonomy, concept.Tag),
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = DateOnly.Parse(end),
            FiscalYear = DateOnly.Parse(end).Year,
            FiscalPeriod = period,
            Value = millions * 1_000_000m,
            Unit = "USD",
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(2025, 2, 14),
            AccessionNumber = "ACME-2025-02-14",
            Note = Note,
            CardNote = CardNote,
            Basis = Basis,
            Marker = Marker,
        };

    /// <summary>A host that holds the figures, whatever it is asked for, and counts the questions.</summary>
    protected sealed class NotedHost(params NotedFigure[] figures) : INotedFigureSource
    {
        public int Asked { get; private set; }

        public Task<IReadOnlyCollection<NotedFigure>> Read(
            EquityIssuer issuer,
            IReadOnlyCollection<FinancialConceptAliases.ConceptRef> concepts,
            CancellationToken cancellationToken
        )
        {
            Asked++;
            return Task.FromResult<IReadOnlyCollection<NotedFigure>>(figures);
        }
    }

    /// <summary>Keeps the warnings a tool logs.</summary>
    protected sealed class Warnings<T> : ILogger<T>
    {
        public List<string> Said { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Said.Add(formatter(state, exception));
        }
    }

    protected sealed record Answer<TCapture>(string Text, TCapture Capture)
    {
        /// <summary>The answer without the lines the noted figures bring: their rows and their footnotes.</summary>
        public string WithoutNoted =>
            string.Join(
                '\n',
                Regex
                    .Replace(Text, @"\n_[^\n]*" + Regex.Escape(Note) + @"_\n", "")
                    .Split('\n')
                    .Where(line => !line.Contains($"| {Basis} |") && !line.Contains(Marker))
            );
    }

    protected async Task<Answer<FinancialStatementCapture>> Statement(
        INotedFigureSource noted,
        string statement = "income",
        int? year = 2024,
        string period = "FY",
        string asOf = null
    )
    {
        using var captured = McpResultCapture.Begin();
        var text = await Statements(noted: noted)
            .GetFinancialStatement("ACME", statement, year, period, asOf);
        return new(text.ReplaceLineEndings("\n"), captured.Get<FinancialStatementCapture>());
    }

    protected async Task<Answer<FinancialFactHistoryCapture>> History(
        INotedFigureSource noted,
        string concept = "net-income",
        string form = null,
        string fromDate = null,
        string toDate = null,
        int maxResults = 40,
        bool asOriginallyReported = false,
        string fiscalPeriod = null
    )
    {
        using var captured = McpResultCapture.Begin();
        var text = await Facts(noted: noted)
            .GetFinancialFact(
                "ACME",
                concept,
                form,
                fromDate,
                toDate,
                maxResults,
                asOriginallyReported,
                fiscalPeriod
            );
        return new(text.ReplaceLineEndings("\n"), captured.Get<FinancialFactHistoryCapture>());
    }
}
