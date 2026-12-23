using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Newtonsoft.Json;

namespace Equibles.FinancialFactsReplay;

/// <summary>
/// Reads SEC's bulk Company Facts archive (companyfacts.zip, one CIK##########.json per filer)
/// into the facts the importer hands its quality filter: every row with an accession, under the
/// taxonomies the importer maps. Ids derive from the CIK and the concept, so a replay at a PR's
/// base and one at its head build the same facts in the same order and compare by index.
/// </summary>
public static class CompanyFactsCorpus
{
    private static readonly JsonSerializer Serializer = JsonSerializer.CreateDefault();

    // Largest first, so the long filers start early and the workers finish together.
    public static List<string> Entries(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip
            .Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderByDescending(e => e.Length)
            .ThenBy(e => e.FullName, StringComparer.Ordinal)
            .Select(e => e.FullName)
            .ToList();
    }

    public static Filer Read(ZipArchive zip, string entry)
    {
        using var reader = new JsonTextReader(new StreamReader(zip.GetEntry(entry)!.Open()));
        var response = Serializer.Deserialize<CompanyFactsResponse>(reader);
        return response?.Facts == null ? null : Build(entry, response);
    }

    public static Filer Build(string entry, CompanyFactsResponse response)
    {
        var issuer = DeterministicId($"cik:{response.Cik}");
        var conceptIds = new Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid>();
        var conceptNames = new Dictionary<Guid, string>();
        var facts = new List<FinancialFact>();
        foreach (var (taxonomyKey, byTag) in response.Facts)
        {
            if (!TryMapTaxonomy(taxonomyKey, out var taxonomy) || byTag == null)
                continue;

            foreach (var (tag, concept) in byTag)
            {
                var id = DeterministicId($"{taxonomy}:{tag}");
                conceptIds[(taxonomy, tag)] = id;
                conceptNames[id] = $"{taxonomyKey}:{tag}";
                foreach (var (unit, values) in concept?.Units ?? [])
                {
                    foreach (var value in values ?? [])
                    {
                        if (value == null || string.IsNullOrWhiteSpace(value.Accn))
                            continue;

                        facts.Add(
                            new FinancialFact
                            {
                                EquityIssuerId = issuer,
                                FinancialConceptId = id,
                                Unit = unit,
                                PeriodType =
                                    value.Start == null
                                        ? FactPeriodType.Instant
                                        : FactPeriodType.Duration,
                                PeriodStart = value.Start ?? value.End,
                                PeriodEnd = value.End,
                                Value = value.Val,
                                FiscalYear = value.Fy ?? value.End.Year,
                                Form =
                                    DocumentType.FromDisplayName(value.Form) ?? DocumentType.Other,
                                FiledDate = value.Filed,
                                AccessionNumber = value.Accn,
                                Frame = value.Frame,
                            }
                        );
                    }
                }
            }
        }

        return new Filer(entry, response.Cik, response.EntityName, facts, conceptIds, conceptNames);
    }

    // FinancialFactsImportService.TryMapTaxonomy: the taxonomies the importer stores.
    private static bool TryMapTaxonomy(string key, out FactTaxonomy taxonomy)
    {
        switch (key?.ToLowerInvariant())
        {
            case "us-gaap":
                taxonomy = FactTaxonomy.UsGaap;
                return true;
            case "dei":
                taxonomy = FactTaxonomy.Dei;
                return true;
            case "ifrs-full":
                taxonomy = FactTaxonomy.IfrsFull;
                return true;
            case "srt":
                taxonomy = FactTaxonomy.Srt;
                return true;
            case "invest":
                taxonomy = FactTaxonomy.Invest;
                return true;
            default:
                taxonomy = default;
                return false;
        }
    }

    private static Guid DeterministicId(string key) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes(key)));
}
