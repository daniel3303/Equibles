namespace Equibles.Messaging.Contracts.Sec;

/// <summary>A document newly stored by an explicitly invoked SEC archive run.</summary>
public sealed record SecArchiveDocumentSaved(
    Guid DocumentId,
    Guid EquityIssuerId,
    string FilerCik,
    string AccessionNumber,
    string Form,
    DateOnly FilingDate
)
{
    public const string QueueName = "sec-archive-document-saved";
}
