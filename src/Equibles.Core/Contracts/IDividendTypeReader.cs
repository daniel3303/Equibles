namespace Equibles.Core.Contracts;

/// <summary>
/// States whether a listing's stored payments are regular or special. Optional: a host that holds no
/// such evidence registers none, and an answer then says nothing about the type of a payment.
/// </summary>
public interface IDividendTypeReader
{
    /// <summary>Reads the types of payments of one listing.</summary>
    /// <param name="equityListingId">The listing that holds every payment asked for.</param>
    /// <param name="payments">The stored payments, as the caller is about to show them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The types by payment id; a payment left out has an unknown type.</returns>
    Task<IReadOnlyDictionary<Guid, StatedDividendType>> Read(
        Guid equityListingId,
        IReadOnlyCollection<DividendTypePayment> payments,
        CancellationToken cancellationToken = default
    );
}
