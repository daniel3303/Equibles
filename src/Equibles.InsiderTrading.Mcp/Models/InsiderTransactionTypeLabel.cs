using Equibles.Core.Extensions;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Models;

internal static class InsiderTransactionTypeLabel
{
    // SEC code M covers both the exercise and the conversion of a derivative, and nearly every
    // such row is an option exercise, so the bare enum name misread it as a conversion.
    public static string Of(TransactionCode code) =>
        code == TransactionCode.Conversion ? "Exercise/Conversion" : code.NameForHumans();

    // In a list of transactions Buy and Sell are reserved for open-market purchases and sales; every
    // other code keeps its own meaning, so comp mechanics are never mistaken for conviction trades.
    public static string InList(TransactionCode code) =>
        code switch
        {
            TransactionCode.Purchase => "Buy",
            TransactionCode.Sale => "Sell",
            _ => Of(code),
        };
}
