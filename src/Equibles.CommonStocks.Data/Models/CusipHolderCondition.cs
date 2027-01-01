namespace Equibles.CommonStocks.Data.Models;

/// <summary>Why the proof of a number stands only when its holders go on to the next one.</summary>
[Flags]
public enum CusipHolderCondition
{
    None = 0,

    /// <summary>A bankruptcy was reported earlier than the change it could explain.</summary>
    OlderBankruptcy = 1,

    /// <summary>No 8-K of the time could have reported a bankruptcy.</summary>
    NoEightK = 2,

    /// <summary>The filing list was not read back far enough to rule out an older bankruptcy.</summary>
    FilingListShort = 4,

    /// <summary>The share moved to another registrant.</summary>
    Succession = 8,

    /// <summary>Only a text search names the company.</summary>
    SearchOnly = 16,

    /// <summary>The number leads to one whose own holders are unread.</summary>
    Chain = 32,
}
