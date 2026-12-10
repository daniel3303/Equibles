using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.XbrlFilings;
using Equibles.Integrations.XbrlFilings.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads the package taxonomy of each filings.xbrl.org ESEF report that holds consolidated facts in the filer's own
/// concepts, and stores what it states about them: their standard labels, and the ESMA anchors that say which IFRS
/// concept each one is a part of, or holds (<see cref="FinancialConceptAnchor"/>), and the summation arcs of the
/// report's calculation linkbase (<see cref="FinancialConceptCalculation"/>). A cycle reads a bounded batch,
/// newest reports first; a failed read backs off and retries a few times.
/// </summary>
[Service]
public class EsefTaxonomyAnchorService(
    DocumentRepository documents,
    FinancialFactRepository facts,
    FinancialConceptRepository concepts,
    FinancialConceptAnchorRepository anchors,
    FinancialConceptCalculationRepository calculations,
    EsefTaxonomyReadRepository reads,
    XbrlFilingsClient client,
    TimeProvider clock,
    ILogger<EsefTaxonomyAnchorService> logger
) : IImporter
{
    /// <summary>
    /// Bump to read every report's taxonomy again after a change to what is stored. Version 2 adds the calculation
    /// arcs.
    /// </summary>
    public const int Version = 2;

    public const int BatchSize = 100;
    public const int MaxAttempts = 4;
    private const int IndexPageSize = 100;
    private const int LabelMaxLength = 512;
    private const int RoleMaxLength = 512;
    private const string Origin = "https://filings.xbrl.org/";

    public async Task Import(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var due = await SelectDue(documents.GetAll(), facts.GetAll(), reads.GetAll(), now)
            .Take(BatchSize)
            .Select(document => new
            {
                document.Id,
                document.SourceUrl,
                document.Issuer.LegalEntityIdentifier,
            })
            .ToListAsync(cancellationToken);
        var filings = new Dictionary<string, List<XbrlFiling>>(StringComparer.Ordinal);
        foreach (var document in due)
        {
            if (
                !await Read(
                    document.Id,
                    document.SourceUrl,
                    document.LegalEntityIdentifier,
                    filings,
                    cancellationToken
                )
            )
                break;
        }
    }

    // Reports read from filings.xbrl.org whose consolidated facts include the filer's own concepts, not yet read at
    // this version, and not resting after a failure.
    internal static IQueryable<Document> SelectDue(
        IQueryable<Document> documents,
        IQueryable<FinancialFact> facts,
        IQueryable<EsefTaxonomyRead> reads,
        DateTime now
    ) =>
        documents
            .Where(document =>
                (
                    document.DocumentType == DocumentType.EsefAnnualReport
                    || document.DocumentType == DocumentType.EsefReport
                )
                && document.SourceUrl.StartsWith(Origin)
                && document.Issuer.LegalEntityIdentifier != null
                && facts.Any(fact =>
                    fact.DocumentId == document.Id
                    && fact.DimensionsKey == ""
                    && fact.FinancialConcept.Taxonomy == FactTaxonomy.Custom
                )
                && !reads.Any(read =>
                    read.DocumentId == document.Id
                    && (
                        read.Version >= Version
                        || read.Attempts >= MaxAttempts
                        || read.NextAttemptAt > now
                    )
                )
            )
            .OrderByDescending(document => document.ReportingDate)
            .ThenBy(document => document.Id);

    // False when the host refused the read, which ends the batch: every later read would be refused too.
    private async Task<bool> Read(
        Guid documentId,
        string sourceUrl,
        string lei,
        Dictionary<string, List<XbrlFiling>> filings,
        CancellationToken cancellationToken
    )
    {
        var read = await reads
            .GetAll()
            .FirstOrDefaultAsync(row => row.DocumentId == documentId, cancellationToken);
        if (read == null)
        {
            read = new EsefTaxonomyRead { DocumentId = documentId };
            reads.Add(read);
        }
        EsefExtensionTaxonomy taxonomy;
        try
        {
            var packageUrl =
                await PackageUrl(lei, sourceUrl, filings, cancellationToken)
                ?? throw new InvalidDataException(
                    "The filing index lists no package for this report."
                );
            taxonomy = EsefExtensionTaxonomyParser.Parse(
                await client.GetPackageTaxonomy(packageUrl, cancellationToken)
            );
        }
        // A host refusing requests says nothing about the report, so the try is not charged to it.
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            logger.LogInformation(
                "ESEF package taxonomy reads stop for this cycle at document {DocumentId}: the host is refusing requests",
                documentId
            );
            return false;
        }
        // Whatever a remote index or package does wrong is this report's failed try: an exception that escaped would
        // leave the report unrecorded and first in every later batch. Database errors in Store still propagate.
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            logger.LogWarning(
                ex,
                "ESEF package taxonomy not read for document {DocumentId}",
                documentId
            );
            read.Attempts++;
            read.NextAttemptAt = clock.GetUtcNow().UtcDateTime.AddDays(Math.Pow(4, read.Attempts));
            read.Failure = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
            await reads.SaveChanges();
            return true;
        }
        await Store(documentId, taxonomy, cancellationToken);
        read.Version = Version;
        read.Attempts = 0;
        read.ReadAt = clock.GetUtcNow().UtcDateTime;
        read.NextAttemptAt = null;
        read.Failure = null;
        await reads.SaveChanges();
        return true;
    }

    private async Task<Uri> PackageUrl(
        string lei,
        string sourceUrl,
        Dictionary<string, List<XbrlFiling>> filings,
        CancellationToken cancellationToken
    )
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var source))
            return null;
        if (!filings.TryGetValue(lei, out var issuerFilings))
        {
            issuerFilings = [];
            for (var page = 1; ; page++)
            {
                var read = await client.GetFilingsOf(lei, page, IndexPageSize, cancellationToken);
                issuerFilings.AddRange(read.Filings);
                if (read.Filings.Count < IndexPageSize || issuerFilings.Count >= read.TotalCount)
                    break;
            }
            filings[lei] = issuerFilings;
        }
        return issuerFilings
            .FirstOrDefault(filing => filing.ReportUrl == source || filing.JsonUrl == source)
            ?.PackageUrl;
    }

    // A filer concept is matched by its local name among the report's own concepts; a name two of them share, or two
    // namespaces of the package declare, is left unanchored rather than guessed.
    private async Task Store(
        Guid documentId,
        EsefExtensionTaxonomy taxonomy,
        CancellationToken cancellationToken
    )
    {
        var reported = await facts
            .GetAll()
            .Where(fact =>
                fact.DocumentId == documentId
                && fact.FinancialConcept.Taxonomy == FactTaxonomy.Custom
            )
            .Select(fact => fact.FinancialConceptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var own = await concepts
            .GetAll()
            .Where(concept => reported.Contains(concept.Id))
            .ToListAsync(cancellationToken);
        var byName = own.GroupBy(
                concept => concept.Tag[(concept.Tag.IndexOf(':') + 1)..],
                StringComparer.Ordinal
            )
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var arcEnds = taxonomy
            .Calculations.SelectMany(arc =>
                new[]
                {
                    (
                        Namespace: arc.ParentNamespace,
                        Name: arc.ParentName,
                        IsIfrs: arc.ParentIsIfrs
                    ),
                    (Namespace: arc.ChildNamespace, Name: arc.ChildName, IsIfrs: arc.ChildIsIfrs),
                }
            )
            .ToList();
        var declared = taxonomy
            .Anchors.Select(anchor => (Namespace: anchor.Namespace, Name: anchor.Name))
            .Concat(taxonomy.Labels.Select(label => (Namespace: label.Namespace, Name: label.Name)))
            .Concat(
                arcEnds
                    .Where(end => !end.IsIfrs)
                    .Select(end => (Namespace: end.Namespace, Name: end.Name))
            )
            .Distinct()
            .GroupBy(concept => concept.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        FinancialConcept Own(string name) =>
            declared.Contains(name) && byName.TryGetValue(name, out var concept) ? concept : null;

        var stated = taxonomy.Anchors.Where(anchor => Own(anchor.Name) != null).ToList();
        // An arc with an unresolved end is skipped, so it creates no IFRS concept either.
        var arcs = taxonomy
            .Calculations.Where(arc =>
                arc.Role.Length <= RoleMaxLength
                && (arc.ParentIsIfrs || Own(arc.ParentName) != null)
                && (arc.ChildIsIfrs || Own(arc.ChildName) != null)
            )
            .ToList();
        var ifrsNames = stated
            .Select(anchor => anchor.IfrsName)
            .Concat(arcs.Where(arc => arc.ParentIsIfrs).Select(arc => arc.ParentName))
            .Concat(arcs.Where(arc => arc.ChildIsIfrs).Select(arc => arc.ChildName))
            .Distinct()
            .ToList();
        var ifrs = await concepts
            .GetAll()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && ifrsNames.Contains(concept.Tag)
            )
            .ToDictionaryAsync(concept => concept.Tag, StringComparer.Ordinal, cancellationToken);
        foreach (var name in ifrsNames.Where(name => !ifrs.ContainsKey(name)))
            ifrs[name] = concepts.Add(
                new FinancialConcept { Taxonomy = FactTaxonomy.IfrsFull, Tag = name }
            );
        FinancialConcept End(string name, bool isIfrs) => isIfrs ? ifrs[name] : Own(name);

        anchors.Delete(await anchors.GetByDocumentId(documentId).ToListAsync(cancellationToken));
        anchors.AddRange(
            stated.Select(anchor => new FinancialConceptAnchor
            {
                DocumentId = documentId,
                FinancialConceptId = Own(anchor.Name).Id,
                IfrsConceptId = ifrs[anchor.IfrsName].Id,
                IfrsIsWider = anchor.IfrsIsWider,
            })
        );
        calculations.Delete(
            await calculations.GetByDocumentId(documentId).ToListAsync(cancellationToken)
        );
        calculations.AddRange(
            arcs.Select(arc => new FinancialConceptCalculation
            {
                DocumentId = documentId,
                Role = arc.Role,
                ParentConceptId = End(arc.ParentName, arc.ParentIsIfrs).Id,
                ChildConceptId = End(arc.ChildName, arc.ChildIsIfrs).Id,
                Weight = arc.Weight,
            })
        );
        foreach (var label in taxonomy.Labels)
        {
            var concept = Own(label.Name);
            if (concept != null && string.IsNullOrEmpty(concept.Label))
                concept.Label =
                    label.Label.Length > LabelMaxLength
                        ? label.Label[..LabelMaxLength]
                        : label.Label;
        }
    }
}
