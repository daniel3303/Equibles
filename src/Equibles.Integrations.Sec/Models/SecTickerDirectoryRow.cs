namespace Equibles.Integrations.Sec.Models;

/// <summary>One row of SEC's ticker and exchange file as stated; a blank exchange stays blank.</summary>
public sealed record SecTickerDirectoryRow(string Cik, string Name, string Ticker, string Exchange);
