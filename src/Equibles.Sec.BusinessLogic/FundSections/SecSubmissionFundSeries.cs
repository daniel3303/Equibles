using System.Net;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// The funds a submission's SEC-HEADER declares, in its order. EDGAR writes them as tags in both header layouts, the
/// <c>.hdr.sgml</c> and the full <c>.txt</c>. A filing that is not about fund series declares none.
/// </summary>
public static class SecSubmissionFundSeries
{
    public static IReadOnlyList<DeclaredFundSeries> Parse(string submission)
    {
        // Only the header counts: a body can quote these tags.
        var headerEnd =
            submission?.IndexOf("</SEC-HEADER>", StringComparison.OrdinalIgnoreCase) ?? -1;
        if (headerEnd < 0)
            return [];

        var funds = new List<DeclaredFundSeries>();
        string seriesId = null;
        string seriesName = null;
        string classId = null;
        string className = null;
        string classTicker = null;
        var classes = new List<DeclaredFundClass>();

        void CloseClass()
        {
            if (classId != null)
                classes.Add(new DeclaredFundClass(classId, className ?? "", classTicker ?? ""));
            classId = className = classTicker = null;
        }

        void CloseSeries()
        {
            CloseClass();
            // A header can list one series twice, such as in the two halves of a merger.
            if (seriesId != null && funds.All(fund => fund.SeriesId != seriesId))
                funds.Add(new DeclaredFundSeries(seriesId, seriesName ?? "", classes));
            seriesId = seriesName = null;
            classes = [];
        }

        foreach (var line in submission.AsSpan(0, headerEnd).EnumerateLines())
        {
            var tag = line.Trim();
            if (tag.IsEmpty || tag[0] != '<')
                continue;

            if (Is(tag, "<SERIES>") || Is(tag, "</SERIES>"))
                CloseSeries();
            else if (Is(tag, "<CLASS-CONTRACT>") || Is(tag, "</CLASS-CONTRACT>"))
                CloseClass();
            else if (ValueOf(tag, "<SERIES-ID>") is { } id)
                seriesId = id;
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
