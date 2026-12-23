namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>A document line behind its 1-based number, as every document text answer prints it.</summary>
public static class NumberedLine
{
    public static string Format(int lineNumber, string content) => $"{lineNumber, 6} │ {content}";
}
