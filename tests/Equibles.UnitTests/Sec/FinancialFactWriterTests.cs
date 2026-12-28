using System.Text.RegularExpressions;

namespace Equibles.UnitTests.Sec;

public class FinancialFactWriterTests
{
    // A concept delete cascades to its facts. Include the raw sets even when a helper only
    // returns a query, as its caller can write through that query without naming the table.
    private static readonly Regex Access = new(
        @"\b(?:Db)?Set\s*<\s*Financial(Fact|Concept)\s*>"
            + @"|\b(DELETE\s+FROM|UPDATE|INSERT\s+INTO|MERGE\s+INTO|COPY|TRUNCATE(?:\s+TABLE)?)\s+[\\ ""]*Financial(Fact|Concept)\b"
            // A table name filled in at run time can be either one in a file that names them.
            + @"|\b(DELETE\s+FROM|INSERT\s+INTO|MERGE\s+INTO|COPY|UPDATE|TRUNCATE(?:\s+TABLE)?)\s+[\\ ""]*\{",
        RegexOptions.IgnoreCase
    );
    private static readonly Regex Mutation = new(
        @"\.\s*(SaveChanges|ExecuteUpdate|ExecuteDelete|Upsert|UpsertRange|Delete|DeleteRange|RemoveRange|Bulk\w+|ExecuteSql\w+)(Async)?\s*\("
            + @"|\b(?:db|dbContext|_context|context|_?\w*factRepository|_?\w*conceptRepository)\s*\.\s*(Add|AddRange|Update|Remove)(Async)?\s*\(",
        RegexOptions.IgnoreCase
    );
    private static readonly Regex Sources = new(
        @"\b(?:Financial(?:Fact|Concept)Repository|IQueryable<Financial(?:Fact|Concept)>)\s+(\w+)"
    );
    private static readonly Regex Model = new(@"\bFinancial(Fact|Concept)(Repository)?\b");

    [Fact]
    public void AccountForFactWritersAndConceptCascades()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Equibles.sln")))
            root = root.Parent;
        var found = new List<string>();
        foreach (
            var path in Directory.EnumerateFiles(
                Path.Combine(root!.FullName, "src"),
                "*.cs",
                SearchOption.AllDirectories
            )
        )
        {
            if (
                path.Split(Path.DirectorySeparatorChar)
                    .Any(p => p is "obj" or "bin" or "Equibles.Migrations")
            )
                continue;
            var text = File.ReadAllText(path);
            if (!Model.IsMatch(text))
                continue;
            var type = Path.GetFileNameWithoutExtension(path);
            var sources = Sources.Matches(text).Select(m => m.Groups[1].Value).ToHashSet();
            var methods = Regex.Split(text, @"(?m)(?=^    (?:private|public|protected|internal) )");
            foreach (var method in methods)
            {
                var body = Regex.Replace(method, @"(?m)^\s*//.*$", "");
                var usesSource =
                    Model.IsMatch(body)
                    || sources.Any(source => Regex.IsMatch(body, $@"\b{source}\s*[.(]"));
                if (!Access.IsMatch(body) && !(usesSource && Mutation.IsMatch(body)))
                    continue;
                var name = Regex.Match(body, @"\b(\w+)\s*\(").Groups[1].Value;
                found.Add($"{type}.{name}");
            }
        }

        found
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    "FinancialFactsImportService.RefreshTransitionForms",
                    "FinancialFactsImportService.FlushFacts",
                    "FinancialFactsImportService.DeleteRejectedFacts",
                    "FinancialFactsImportService.PeriodicFilingFills",
                    "FinancialFactsImportService.DeleteSupersededFilingFills",
                    "XbrlFactExtractionService.RemoveSupersededPerShare",
                    "XbrlFactExtractionService.WithdrawPeriodicFills",
                    "XbrlFactExtractionService.TakeCoveredTotalsPrecision",
                    "XbrlFactExtractionService.FlushFacts",
                    "UnreadableFigureGate.Withdraw",
                    "UnreadableFigureGate.Record",
                    "PerShareScaleGate.CorrectEarlierReads",
                    "PerShareScaleGate.Write",
                    "PerShareScaleGate.SlotOf",
                    "PerShareScaleGate.Restore",
                    // Every report figure table of an issuer merge, inside MergeCore's locks.
                    "EquityReportFigureTables.Withdraw",
                    // Instant balance concepts and their refusal ledger.
                    "BalanceSheetRefusalGate.Load",
                    "BalanceSheetRefusalGate.Apply",
                    "BalanceSheetRefusalGate.Restore",
                    // Concept metadata and anchors, never concept deletion.
                    "ConceptMetadataService.ApplyMetadata",
                    "EsefTaxonomyAnchorService.Store",
                    "FinancialFactsImportService.ResolveConcepts",
                    "XbrlFactExtractionService.ResolveConcepts",
                    // Raw reads for evidence, coverage and work selection.
                    "XbrlFactsExtractionWorker.DrainDocuments",
                    "XbrlFactExtractionService.HasCompanyFactsCoverage",
                    "XbrlFactExtractionService.CompanyFactsStatesCoverCount",
                    "BalanceSheetRefusalGate.IssuersDue",
                    "BalanceSheetRefusalGate.ConceptsRead",
                    "FinancialFactRepository.GetConcepts",
                    "FiscalCalendarEvidenceReader.Read",
                    "PerShareScaleGate.SettleJsonCopies",
                    "PerShareScaleGate.LoadEvidence",
                    "PerShareCurrencyEvidence.OtherReportCurrencies",
                    "PerShareCurrencyEvidence.Figures",
                    "PerShareCurrencyReplay.Due",
                    "CoverEvidenceReplay.PerShareKeys",
                    "CoverEvidenceReplay.PerShareConcepts",
                    "PrintedMoneyScaleCheckRepository.GetTotalAssetsConcepts",
                    "PrintedMoneyScaleCheckRepository.GetTotalAssets",
                    "PerShareScaleReplay.PerShareConcepts",
                    "PerShareScaleReplay.PerShareFigures",
                    "PerShareScaleReplay.Due",
                },
                "new writers must participate in publication or explain their exclusion"
            );
    }
}
