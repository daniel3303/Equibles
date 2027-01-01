namespace Equibles.CommonStocks.Data.Models;

public enum OneForOneTestResult
{
    Failed = 0,
    Passed = 1,

    /// <summary>What the test rests on was not read. It counts as little as a failure.</summary>
    Unread = 2,
}
