namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>
/// The rows of one accession an issuer merge deleted from one report figure table. The database compared accessions byte
/// for byte. A null accession stands for the withdrawn rows that state none, so the rows add up to the table's withdrawal.
/// </summary>
public sealed record EquityWithdrawnAccession(string Table, string AccessionNumber, int Rows);
