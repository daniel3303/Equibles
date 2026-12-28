namespace Equibles.Sec.FinancialFacts.HostedService.Models;

public class PrintedMoneyScaleCheckResult
{
    /// <summary>Includes reports that disappeared before their turn.</summary>
    public int Selected { get; set; }

    /// <summary>The reports that got a verdict.</summary>
    public int Judged { get; set; }

    public int Contradicted { get; set; }

    /// <summary>The reports that were too large, took too long or could not be read.</summary>
    public int NotJudged { get; set; }

    /// <summary>Includes successful reads with no eligible figures.</summary>
    public int PerShareObserved { get; set; }

    public int PerShareNotJudged { get; set; }

    public int Checked => Judged + NotJudged + PerShareObserved + PerShareNotJudged;
}
