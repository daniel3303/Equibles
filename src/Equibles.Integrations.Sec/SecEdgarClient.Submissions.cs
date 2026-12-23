using System.Globalization;
using System.IO;
using Equibles.Integrations.Sec.Models;
using Equibles.Integrations.Sec.Models.Responses;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    public async Task<SecSubmissionsIndex> GetSubmissionsIndex(
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        var formattedCik = ValidateSubmissionsCik(cik);
        using var stopOrCaller = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _hostStopping
        );
        var url = BuildUrl($"/submissions/CIK{formattedCik}.json");
        var response = await ReadSubmissionsIndex(url, formattedCik, stopOrCaller.Token);
        var index = MapSubmissionsIndex(response, formattedCik);
        stopOrCaller.Token.ThrowIfCancellationRequested();
        return index;
    }

    private static SecSubmissionsIndex MapSubmissionsIndex(
        SubmissionsIndexResponse response,
        string formattedCik
    )
    {
        var pages = new List<SecSubmissionsArchivePage>();
        foreach (var archive in response.Filings.Files ?? [])
        {
            if (!IsSubmissionsArchiveName(archive?.Name, formattedCik))
                throw new InvalidDataException("SEC submissions listed an invalid archive name");

            var from = ParseSubmissionsDate(archive.FilingFrom);
            var to = ParseSubmissionsDate(archive.FilingTo);
            if (from > to)
                (from, to) = (null, null);

            pages.Add(new(archive.Name, from, to, archive.FilingCount, archive.Size));
        }

        var recent = MapSubmissionRows(response.Filings.Recent);
        return new(formattedCik, recent, pages.AsReadOnly());
    }

    public async Task<IReadOnlyList<SecSubmissionFiling>> GetSubmissionsArchivePage(
        string cik,
        string pageName,
        CancellationToken cancellationToken = default
    )
    {
        var formattedCik = ValidateSubmissionsCik(cik);
        if (!IsSubmissionsArchiveName(pageName, formattedCik))
            throw new ArgumentException(
                "A canonical SEC archive name for the CIK is required",
                nameof(pageName)
            );

        using var stopOrCaller = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _hostStopping
        );
        var token = stopOrCaller.Token;
        var mainUrl = BuildUrl($"/submissions/CIK{formattedCik}.json");
        var index = await ReadSubmissionsIndex(mainUrl, formattedCik, token);
        if (index.Filings.Files?.Any(file => file?.Name == pageName) != true)
            throw new ArgumentException(
                "The SEC submissions index does not list this archive",
                nameof(pageName)
            );

        var content = await GetCachedSubmissionsArtifact(
            mainUrl,
            BuildUrl($"/submissions/{pageName}"),
            cancellationToken: token
        );
        var rows = ParseSubmissionsArchivePage(content, formattedCik);
        token.ThrowIfCancellationRequested();
        return rows;
    }

    private static IReadOnlyList<SecSubmissionFiling> ParseSubmissionsArchivePage(
        string content,
        string formattedCik
    )
    {
        var page = JsonConvert.DeserializeObject<SubmissionFilingColumns>(content);
        if (page?.AccessionNumber == null)
            throw new InvalidDataException("SEC submissions archive lacks an accession column");
        if (
            page.Cik != null
            && (
                page.Cik.Type is not (JTokenType.Integer or JTokenType.String)
                || !IsRequestedSubmissionsCik(page.Cik.ToString(), formattedCik)
            )
        )
            throw new InvalidDataException(
                "SEC submissions archive does not identify the requested CIK"
            );

        return MapSubmissionRows(page);
    }

    private async Task<SubmissionsIndexResponse> ReadSubmissionsIndex(
        string mainUrl,
        string formattedCik,
        CancellationToken cancellationToken
    )
    {
        var content = await GetCachedSubmissions(mainUrl, cancellationToken: cancellationToken);
        return ParseSubmissionsIndex(content, formattedCik, cancellationToken);
    }

    private static SubmissionsIndexResponse ParseSubmissionsIndex(
        string content,
        string formattedCik,
        CancellationToken cancellationToken
    )
    {
        var response = JsonConvert.DeserializeObject<SubmissionsIndexResponse>(content);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsRequestedSubmissionsCik(response?.Cik, formattedCik))
            throw new InvalidDataException(
                "SEC submissions index does not identify the requested CIK"
            );
        if (response.Filings == null)
            throw new InvalidDataException("SEC submissions index lacks a filings directory");
        if (response.Filings.Recent is { AccessionNumber: null })
            throw new InvalidDataException(
                "SEC submissions recent filings lack an accession column"
            );

        return response;
    }

    internal static string ValidateSubmissionsCik(string cik) =>
        IsNumericSubmissionsCik(cik)
            ? FormatCik(cik)
            : throw new ArgumentException("A numeric SEC CIK is required", nameof(cik));

    private static bool IsRequestedSubmissionsCik(string cik, string formattedCik) =>
        IsNumericSubmissionsCik(cik) && FormatCik(cik) == formattedCik;

    private static bool IsNumericSubmissionsCik(string cik) =>
        cik is { Length: > 0 and <= 10 }
        && cik.All(char.IsAsciiDigit)
        && cik.Any(digit => digit != '0');

    private static bool IsSubmissionsArchiveName(string name, string formattedCik)
    {
        var prefix = $"CIK{formattedCik}-submissions-";
        const string suffix = ".json";
        if (
            name?.Length != prefix.Length + 3 + suffix.Length
            || !name.StartsWith(prefix, StringComparison.Ordinal)
            || !name.EndsWith(suffix, StringComparison.Ordinal)
        )
            return false;

        var number = name.AsSpan(prefix.Length, 3);
        return number.IndexOfAnyExceptInRange('0', '9') < 0 && !number.SequenceEqual("000");
    }

    private static DateOnly? ParseSubmissionsDate(string value) =>
        DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : null;

    private static IReadOnlyList<SecSubmissionFiling> MapSubmissionRows(
        SubmissionFilingColumns rows
    )
    {
        if (rows == null)
            return [];

        // All other columns can be ragged and still describe the accession at the same offset.
        var filings = new List<SecSubmissionFiling>(rows.AccessionNumber.Count);
        for (var i = 0; i < rows.AccessionNumber.Count; i++)
        {
            filings.Add(
                new(
                    rows.AccessionNumber[i],
                    ParseSubmissionsDate(SubmissionColumnAt(rows.FilingDate, i)),
                    ParseSubmissionsDate(SubmissionColumnAt(rows.ReportDate, i)),
                    SubmissionColumnAt(rows.Form, i),
                    SubmissionColumnAt(rows.PrimaryDocument, i),
                    SubmissionColumnAt(rows.PrimaryDocDescription, i),
                    SubmissionColumnAt(rows.Items, i),
                    SubmissionColumnAt(rows.FileNumber, i),
                    SubmissionColumnAt(rows.Size, i)
                )
            );
        }
        return filings.AsReadOnly();
    }

    private static T SubmissionColumnAt<T>(List<T> column, int index) =>
        column?.Count > index ? column[index] : default;
}
