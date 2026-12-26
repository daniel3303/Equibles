using Equibles.Errors.Data.Models;

namespace Equibles.Web.Models;

public class SystemStatusViewModel
{
    public bool DatabaseConnected { get; set; }
    public bool McpApiKeyConfigured { get; set; }
    public List<WorkerStatus> Workers { get; set; } = [];
    public List<Error> RecentErrors { get; set; } = [];

    // The error list could not be read, so an empty list says nothing.
    public bool RecentErrorsUnavailable { get; set; }

    // Null when the database did not answer, or has no statistics for the table yet.
    public long? TotalErrorCount { get; set; }

    // Exact up to StatusCountService.UnseenErrorLimit, where counting stops.
    public int? UnseenErrorCount { get; set; }

    // Estimated row counts, null when unknown; StatusCountService says why they are estimates.
    public long? StockCount { get; set; }
    public long? DocumentCount { get; set; }
    public long? InsiderTransactionCount { get; set; }
    public long? CongressionalTradeCount { get; set; }
    public long? InstitutionalHoldingCount { get; set; }
    public long? FailToDeliverCount { get; set; }
    public long? FredObservationCount { get; set; }
    public long? DailyStockPriceCount { get; set; }
    public long? CftcPositionReportCount { get; set; }
    public long? CboePutCallRatioCount { get; set; }
    public long? CboeVixDailyCount { get; set; }
}

public class WorkerStatus
{
    public string Name { get; set; }
    public string Description { get; set; }
    public bool Active { get; set; }
    public string Reason { get; set; }

    // A page where the worker is set up, linked from its row.
    public string ManageUrl { get; set; }
}
