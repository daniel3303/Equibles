namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// One row of SEC's ticker and exchange file as stated. A blank name or exchange is passed on as it
/// came; identity evidence stores it as a missing one, since neither states anything.
/// </summary>
public sealed record SecTickerDirectoryRow(string Cik, string Name, string Ticker, string Exchange);
