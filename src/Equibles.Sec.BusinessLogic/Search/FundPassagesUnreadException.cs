namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// A search about one fund found nothing to show, but passages that may match could not be told apart from another
/// fund's because their document was not read. Distinct from an empty result, which would read as "this fund's filings
/// say nothing about it". The message says what the caller should do.
/// </summary>
public sealed class FundPassagesUnreadException() : Exception(Advice)
{
    public const string Advice =
        "Some of this fund's passages could not be read, so finding no match proves nothing. Retry the same call, or narrow it with a date window or a document type.";
}
