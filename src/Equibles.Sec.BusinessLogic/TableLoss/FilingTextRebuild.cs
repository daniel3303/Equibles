using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>A filing's text made anew from its retained page, or why it must not take the stored text's place.</summary>
public record FilingTextRebuild
{
    /// <summary>The new text, or null when it is deferred.</summary>
    public string Text { get; init; }

    public FilingTextDeferral? Deferral { get; init; }

    /// <summary>What was lost or left over, for audit.</summary>
    public string Detail { get; init; }
}
