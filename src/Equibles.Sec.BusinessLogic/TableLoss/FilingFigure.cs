namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>A number as a filing states it, whatever the cells around it: "$ (8,036" | ")" is -8036.</summary>
/// <param name="Digits">The digits with their decimal point, or <see cref="Nil"/>.</param>
/// <param name="Column">Which cell of the row it starts in, empty cells counted.</param>
internal readonly record struct FilingFigure(string Digits, bool Negative, bool Percent, int Column)
{
    public const string Nil = "—";

    public bool IsNil => Digits == Nil;

    public string Token => Negative ? $"-{Digits}" : Digits;

    public override string ToString() => Percent ? $"{Token}%" : Token;
}
