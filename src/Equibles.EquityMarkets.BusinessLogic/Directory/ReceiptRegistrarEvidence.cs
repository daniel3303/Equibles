using Equibles.EquityMarkets.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// What the register says about the entity GLEIF maps a receipt's ISIN to: the lines the relevant venues file for the
// ISINs GLEIF relates to it, and the receipts the register names the line's own issuer for.
public sealed record ReceiptRegistrarEvidence(
    IReadOnlyCollection<FirdsInstrumentRecord> RegisteredLines,
    IReadOnlyCollection<string> IssuerReceipts
);
