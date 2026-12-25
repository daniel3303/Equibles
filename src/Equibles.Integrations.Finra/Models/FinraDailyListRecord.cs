namespace Equibles.Integrations.Finra.Models;

public sealed class FinraDailyListRecord
{
    public const string KeyField = "OTCDailyListID";

    public string OtcDailyListId { get; init; }
    public string DividendMasterId { get; init; }
    public string DailyListDatetime { get; init; }
    public string ExDateText { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public DateOnly CalendarDay { get; init; }
    public DateOnly? ExDate { get; init; }
    public string EventCode { get; init; }
    public string Reason { get; init; }
    public string OldSymbol { get; init; }
    public string NewSymbol { get; init; }
    public string OldMarket { get; init; }
    public string NewMarket { get; init; }
    public string OldClass { get; init; }
    public string NewClass { get; init; }
    public string AddFlag { get; init; }
    public string DeleteFlag { get; init; }
    public string ChangeSymbolFlag { get; init; }
    public string ForwardRate { get; init; }
    public string ReverseRate { get; init; }
    public string OldAdrRate { get; init; }
    public string NewAdrRate { get; init; }
    public string PayloadJson { get; init; }
    public string PayloadDigest { get; init; }
}
