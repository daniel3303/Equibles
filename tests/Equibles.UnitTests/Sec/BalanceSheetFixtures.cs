using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.UnitTests.Sec;

// Reads the recorded balance sheets of Sec/Fixtures as the figures BalanceSheetEvaluator judges.
internal static class BalanceSheetFixtures
{
    public static List<BalanceSheetFigure> CompanyFacts(string name)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            Read($"companyfacts-{name}.json")
        );
        return response
            .Facts.SelectMany(taxonomy =>
                taxonomy.Value.SelectMany(concept =>
                    concept.Value.Units.SelectMany(unit =>
                        unit.Value.Select(value => new BalanceSheetFigure(
                            Taxonomy(taxonomy.Key),
                            concept.Key,
                            unit.Key,
                            value.End,
                            value.Accn,
                            DocumentType.FromDisplayName(value.Form) ?? DocumentType.Other,
                            value.Filed,
                            FinancialFactSource.CompanyFacts,
                            value.Val
                        ))
                    )
                )
            )
            .ToList();
    }

    public static List<BalanceSheetFigure> FilingXbrl(string name)
    {
        var filing = JObject.Parse(Read($"filing-xbrl-{name}.json"));
        var accession = (string)filing["accession"];
        var form = DocumentType.FromDisplayName((string)filing["form"]);
        var filed = DateOnly.Parse((string)filing["filed"]);
        return filing["facts"]
            .Select(fact => new BalanceSheetFigure(
                Taxonomy((string)fact["taxonomy"]),
                (string)fact["tag"],
                (string)fact["unit"],
                DateOnly.Parse((string)fact["date"]),
                accession,
                form,
                filed,
                FinancialFactSource.FilingXbrl,
                (decimal)fact["value"]
            ))
            .ToList();
    }

    private static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));

    private static FactTaxonomy Taxonomy(string key) =>
        key switch
        {
            "us-gaap" => FactTaxonomy.UsGaap,
            "ifrs-full" => FactTaxonomy.IfrsFull,
            _ => throw new InvalidDataException($"Unexpected taxonomy {key}."),
        };
}
