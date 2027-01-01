namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// What the cover page count, the usual size of the filer's earnings, or the price paid for the shares says. It never
/// proves a scale by itself: it stops a proof, or lets a single one refuse a count.
/// </summary>
public enum ShareCountScaleGuard
{
    Silent = 0,
    SpeaksForFiled = 1,
    SpeaksForProven = 2,
}
