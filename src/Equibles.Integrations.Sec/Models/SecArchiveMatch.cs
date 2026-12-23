namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// How one listing row answers an archive selection. When listings repeat an accession, the row
/// whose match is declared last here wins, so evidence in favour of a filing is never dropped.
/// </summary>
public enum SecArchiveMatch
{
    OutsideWindow,
    ExcludedForm,
    ExcludedItem,

    /// <summary>The listing gives no filing date or no form: a reported gap.</summary>
    UnknownDateOrForm,

    /// <summary>The form is restricted by item and the listing's item codes are absent or malformed.</summary>
    UnknownItems,
    InvalidAccession,
    Selected,
}
