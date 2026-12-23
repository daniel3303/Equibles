using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>What is proven about one archive selection. Only the last two assert complete content.</summary>
public enum SecArchivePhase
{
    [Display(Name = "Enumerating")]
    Enumerating,

    [Display(Name = "Retry due")]
    RetryDue,

    [Display(Name = "Enumerated with gaps")]
    EnumeratedWithGaps,

    /// <summary>Every selected filing's content is held; some of it is not searchable yet.</summary>
    [Display(Name = "Awaiting chunks")]
    AwaitingChunks,

    [Display(Name = "Verified")]
    Verified,
}
