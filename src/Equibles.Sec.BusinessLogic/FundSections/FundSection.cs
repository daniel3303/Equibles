namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>A stretch of a filing's stored text that belongs to one fund: from Start, up to but without End.</summary>
public readonly record struct FundSection(string SeriesId, int Start, int End);
