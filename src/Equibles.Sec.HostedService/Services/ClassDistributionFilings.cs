using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

[Service]
public class ClassDistributionFilings(
    DocumentRepository documents,
    IFileManager files,
    ISecEdgarClient edgar,
    ISecDocumentHtmlNormalizer normalizer,
    ISecDocumentHtmlToMarkdownConverter converter
)
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int WindowDays = 45;

    internal sealed record Report(string Accession, Guid? ContentId, string Text);

    private IQueryable<Document> Reports(Guid issuerId, DateOnly exDate) =>
        documents
            .GetAll()
            .AsNoTracking()
            .Where(document =>
                document.EquityIssuerId == issuerId
                && document.ReportingDate >= exDate
                && document.ReportingDate <= exDate.AddDays(WindowDays)
                && (
                    document.DocumentType == DocumentType.TenQ
                    || document.DocumentType == DocumentType.TenK
                    || document.DocumentType == DocumentType.TenQa
                    || document.DocumentType == DocumentType.TenKa
                )
            );

    internal async Task<bool> StillCurrent(
        Guid issuerId,
        DateOnly exDate,
        Report report,
        CancellationToken token
    )
    {
        var ids = await Reports(issuerId, exDate)
            .Select(document => document.ContentId)
            .Take(2)
            .ToListAsync(token);
        return report.ContentId.HasValue
            ? ids.Count == 1 && ids[0] == report.ContentId
            : ids.Count == 0;
    }

    internal async Task<Report> Read(
        Guid issuerId,
        string cik,
        DateOnly exDate,
        CancellationToken token
    )
    {
        var stored = await Reports(issuerId, exDate)
            .Select(d => new
            {
                d.DocumentType,
                d.AccessionNumber,
                d.ContentId,
                d.Content.Size,
                d.SourceUrl,
            })
            .Take(2)
            .ToListAsync(token);
        // An amendment or competing report needs reconciliation. Never pick the text that happens to match.
        if (stored.Count > 1)
            return null;
        if (stored.Count == 1)
        {
            var report = stored[0];
            if (
                report.DocumentType == DocumentType.TenQa
                || report.DocumentType == DocumentType.TenKa
                || report.Size is <= 0 or > MaxBytes
                || string.IsNullOrEmpty(report.AccessionNumber)
                || !Uri.TryCreate(report.SourceUrl, UriKind.Absolute, out var url)
                || url.Host != "www.sec.gov"
                || !url.AbsolutePath.StartsWith(
                    "/Archives/edgar/data/",
                    StringComparison.OrdinalIgnoreCase
                )
                || url.Segments.Length < 6
                || CikNormalizer.Canonicalize(url.Segments[4].TrimEnd('/'))
                    != CikNormalizer.Canonicalize(cik)
            )
                return null;
            var file = await Reports(issuerId, exDate)
                .Where(d => d.ContentId == report.ContentId)
                .Include(d => d.Content)
                    .ThenInclude(f => f.FileContent)
                .SingleOrDefaultAsync(token);
            if (file == null)
                return null;
            var bytes = await files.GetContent(file.Content);
            return bytes is { Length: > 0 and <= MaxBytes }
                ? new Report(
                    report.AccessionNumber,
                    report.ContentId,
                    Encoding.UTF8.GetString(bytes)
                )
                : null;
        }

        // Older charts can predate local filing coverage. Fetch just the primary report, without importing it.
        var end = exDate.AddDays(WindowDays);
        var index = await edgar.GetCompanyFilings(cik, fromDate: exDate, toDate: end);
        token.ThrowIfCancellationRequested();
        var reports = index
            .Where(f =>
                f.Form is "10-Q" or "10-K" or "10-Q/A" or "10-K/A"
                && f.FilingDate >= exDate
                && f.FilingDate <= end
            )
            .Take(2)
            .ToList();
        if (reports.Count != 1)
            return null;
        var filing = reports[0];
        if (
            filing.Form is not ("10-Q" or "10-K")
            || CikNormalizer.Canonicalize(filing.Cik) != CikNormalizer.Canonicalize(cik)
            || string.IsNullOrWhiteSpace(filing.AccessionNumber)
            || string.IsNullOrWhiteSpace(filing.PrimaryDocument)
        )
            return null;
        var html = await edgar.GetDocumentFileBytesBehindOthers(
            cik,
            filing.AccessionNumber,
            filing.PrimaryDocument,
            token
        );
        if (html is not { Length: > 0 and <= MaxBytes })
            return null;
        var text = converter.Convert(normalizer.NormalizeFragment(Encoding.UTF8.GetString(html)));
        return new Report(filing.AccessionNumber, null, text);
    }
}
