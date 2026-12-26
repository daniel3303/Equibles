using System.Net;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// The funds a submission's SEC-HEADER declares, in its order. EDGAR writes them as tags in both header layouts, the
/// <c>.hdr.sgml</c> and the full <c>.txt</c>. A filing that is not about fund series declares none.
/// </summary>
public static class SecSubmissionFundSeries
{
    internal static bool IsValidSeriesId(string seriesId) =>
        seriesId is { Length: >= 2 and <= DocumentFundSeries.SeriesIdMaxLength }
        && seriesId[0] is 'S' or 's'
        && seriesId.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    public static IReadOnlyList<DeclaredFundSeries> Parse(string submission)
    {
        // Only the header counts: a body can quote these tags.
        var headerEnd =
            submission?.IndexOf("</SEC-HEADER>", StringComparison.OrdinalIgnoreCase) ?? -1;
        if (headerEnd < 0)
            return [];

        var funds = new List<DeclaredFundSeries>();
        var inSeries = false;
        string seriesId = null;
        string seriesName = null;
        string classId = null;
        string className = null;
        string classTicker = null;
        var classes = new List<DeclaredFundClass>();

        void CloseClass()
        {
            if (classId != null)
                AddOrMergeClass(
                    classes,
                    new DeclaredFundClass(classId, className ?? "", classTicker ?? "")
                );
            classId = className = classTicker = null;
        }

        void CloseSeries()
        {
            CloseClass();
            if (!inSeries && seriesId == null && seriesName == null && classes.Count == 0)
                return;

            // A header can list one series twice, such as in the two halves of a merger or when adding a class;
            // an incomplete <SERIES> block without a valid <SERIES-ID> stays with an empty id so the filing is
            // never mistaken for a single-fund report.
            if (seriesId != null)
            {
                var existingIndex = funds.FindIndex(fund =>
                    string.Equals(fund.SeriesId, seriesId, StringComparison.OrdinalIgnoreCase)
                );
                if (existingIndex < 0)
                {
                    funds.Add(new DeclaredFundSeries(seriesId, seriesName ?? "", classes));
                }
                else
                {
                    var existing = funds[existingIndex];
                    var mergedClasses = existing.Classes.ToList();
                    foreach (var declared in classes)
                        AddOrMergeClass(mergedClasses, declared);
                    funds[existingIndex] = new DeclaredFundSeries(
                        existing.SeriesId,
                        existing.Name.Length > 0 ? existing.Name : seriesName ?? "",
                        mergedClasses
                    );
                }
            }
            else
            {
                funds.Add(new DeclaredFundSeries("", seriesName ?? "", classes));
            }

            inSeries = false;
            seriesId = seriesName = null;
            classes = [];
        }

        foreach (var line in submission.AsSpan(0, headerEnd).EnumerateLines())
        {
            var tag = line.Trim();
            if (tag.IsEmpty || tag[0] != '<')
                continue;

            if (Is(tag, "<SERIES>"))
            {
                CloseSeries();
                inSeries = true;
            }
            else if (Is(tag, "</SERIES>"))
                CloseSeries();
            else if (Is(tag, "<CLASS-CONTRACT>") || Is(tag, "</CLASS-CONTRACT>"))
                CloseClass();
            else if (ValueOf(tag, "<SERIES-ID>") is { } id)
                seriesId = IsValidSeriesId(id) ? id.ToUpperInvariant() : null;
            else if (ValueOf(tag, "<SERIES-NAME>") is { } name)
                seriesName = name;
            else if (ValueOf(tag, "<CLASS-CONTRACT-ID>") is { } contractId)
                classId = contractId;
            else if (ValueOf(tag, "<CLASS-CONTRACT-NAME>") is { } contractName)
                className = contractName;
            else if (ValueOf(tag, "<CLASS-CONTRACT-TICKER-SYMBOL>") is { } ticker)
                classTicker = ticker;
        }

        CloseSeries();
        return funds;
    }

    private static void AddOrMergeClass(List<DeclaredFundClass> target, DeclaredFundClass incoming)
    {
        var index = target.FindIndex(existing =>
            string.Equals(existing.ClassId, incoming.ClassId, StringComparison.OrdinalIgnoreCase)
        );
        if (index < 0)
        {
            target.Add(incoming);
            return;
        }

        var current = target[index];
        target[index] = new DeclaredFundClass(
            current.ClassId,
            current.Name.Length > 0 ? current.Name : incoming.Name,
            current.Ticker.Length > 0 ? current.Ticker : incoming.Ticker
        );
    }

    private static bool Is(ReadOnlySpan<char> line, string tag) =>
        line.Equals(tag, StringComparison.OrdinalIgnoreCase);

    private static string ValueOf(ReadOnlySpan<char> line, string tag)
    {
        if (!line.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
            return null;
        var value = WebUtility.HtmlDecode(line[tag.Length..].Trim().ToString());
        return value.Length == 0 ? null : value;
    }
}
