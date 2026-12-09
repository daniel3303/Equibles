using Equibles.Integrations.DelayedTrades;

namespace Equibles.Integrations.Xetra.DelayedTrades;

// The terms every figure derived from Deutsche Börse's delayed post-trade files is published under. The Terms of
// Use the file service shows ask for no notice wording, so the notice names the source and links the terms.
public static class XetraDelayedTradeTerms
{
    public const string SourceKey = "xetra";
    public const string SourceName = "Deutsche Börse";
    public const string TermsUrl =
        "https://mds.deutsche-boerse.com/mds-en/real-time-data/Delayed-data";

    public const string Notice =
        "Delayed trade data provided by Deutsche Börse AG under its Terms of Use for Delayed Data.";

    public static readonly DelayedTradeAttribution Attribution = new(SourceName, TermsUrl, Notice);
}
