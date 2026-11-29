using Equibles.Integrations.GovernmentContracts.Models;

namespace Equibles.Integrations.GovernmentContracts.Contracts;

public interface IUsaSpendingClient
{
    /// <summary>
    /// Fetches every federal procurement contract award (award types A/B/C/D) whose
    /// action date falls within <paramref name="startDate"/>..<paramref name="endDate"/>
    /// and whose award amount is at least <paramref name="minimumAmount"/>. Dense
    /// windows are handled internally with an amount-descending cursor (and, for
    /// pathological same-amount tie runs, date bisection), so callers get the complete
    /// set regardless of window density; only a single day with 10,000+ awards tied at
    /// the exact same amount is truncated, and that is logged loudly.
    /// </summary>
    Task<List<UsaSpendingAwardRecord>> GetContractAwards(
        DateOnly startDate,
        DateOnly endDate,
        decimal minimumAmount,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches the recipient profile for a level-qualified recipient hash (the
    /// <c>recipient_id</c> carried on award rows), exposing the SAM-registered corporate
    /// family. Returns null when the endpoint answers 404 — an unknown or profileless
    /// recipient is an answer, not a fault. Transport failures and server errors throw
    /// after the client's retry ladder, exactly like the award search.
    /// </summary>
    Task<UsaSpendingRecipientProfile> GetRecipientProfile(
        string recipientId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches the recipient profile of a SAM unique entity id. Returns null when USAspending
    /// holds no recipient under it: an entity named only on subaward reports never became one.
    /// </summary>
    Task<UsaSpendingRecipientProfile> GetRecipientProfileByUei(
        string uei,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Asks USAspending to generate a download of every contract subaward report whose action
    /// date falls within <paramref name="startDate"/>..<paramref name="endDate"/>. Generation
    /// takes minutes to hours; the answer names the file to ask <see cref="GetDownloadStatus"/> about.
    /// </summary>
    Task<UsaSpendingDownload> RequestSubawardDownload(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default
    );

    /// <summary>Where a requested download stands.</summary>
    Task<UsaSpendingDownload> GetDownloadStatus(
        string fileName,
        CancellationToken cancellationToken = default
    );

    /// <summary>Copies a finished download into <paramref name="destination"/>, from its start.</summary>
    Task DownloadFile(
        string fileUrl,
        Stream destination,
        CancellationToken cancellationToken = default
    );
}
