using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Paging;

// One page of matching transactions newest first: its rows, the matching row they start at, whether its first or last
// trade day runs past it (only a day longer than a page can finish does), and the day an earlier page finished when the
// offset asked for fell inside it.
internal sealed record InsiderTransactionPage(
    List<InsiderTransaction> Rows,
    int Start,
    bool StartsMidDay,
    bool EndsMidDay,
    DateOnly? FinishedDay
);
