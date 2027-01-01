using Equibles.Core.Extensions;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>Keeps on a document the funds its filing declares and where each one is in the stored text.</summary>
public static class DocumentFunds
{
    /// <summary>
    /// Records the funds the submission's header declares. A document that already has them keeps them: a filing's
    /// header never changes.
    /// </summary>
    public static void Declare(Document document, string submission)
    {
        if (document.FundSeries.Count > 0)
            return;
        var declared = SecSubmissionFundSeries.Parse(submission);
        if (
            declared.Count == 0
            || declared.Any(fund => !SecSubmissionFundSeries.IsValidSeriesId(fund.SeriesId))
        )
            return;
        document.FundSeries.AddRange(
            declared.Select(fund => new DocumentFundSeries
            {
                SeriesId = fund.SeriesId,
                Name = fund.Name.TruncateToFit(DocumentFundSeries.NameMaxLength),
                ClassIds = fund.Classes.Select(item => item.ClassId).ToList(),
                ClassNames = fund.Classes.Select(item => item.Name).ToList(),
                ClassTickers = fund.Classes.Select(item => item.Ticker).ToList(),
            })
        );
    }

    /// <summary>Finds the sections again in this text, which must be the document's stored text.</summary>
    public static void Locate(Document document, string text)
    {
        if (document.FundSeries.Count == 0)
            return;
        var funds = document
            .FundSeries.OrderBy(fund => fund.SeriesId, StringComparer.Ordinal)
            .Select(fund => new DeclaredFundSeries(
                fund.SeriesId,
                fund.Name,
                fund.ClassIds.Select(
                        (id, index) =>
                            new DeclaredFundClass(
                                id,
                                fund.ClassNames[index],
                                fund.ClassTickers[index]
                            )
                    )
                    .ToList()
            ))
            .ToList();

        document.FundSections.Clear();
        document.FundSections.AddRange(
            FundSectionReader
                .Read(text, funds)
                .Select(section => new DocumentFundSection
                {
                    SeriesId = section.SeriesId,
                    StartPosition = section.Start,
                    EndPosition = section.End,
                })
        );
    }
}
