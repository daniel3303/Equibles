using System.Text;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>Passes text on for as long as the budget allows.</summary>
internal sealed class EsefBudgetedWriter(TextWriter output, EsefRewriteBudget budget) : TextWriter
{
    public override Encoding Encoding => output.Encoding;

    public override void Write(char value)
    {
        budget.Write(1);
        output.Write(value);
    }

    public override void Write(char[] buffer, int index, int count)
    {
        budget.Write(count);
        output.Write(buffer, index, count);
    }

    public override void Flush() => output.Flush();
}
