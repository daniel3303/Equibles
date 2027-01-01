using System.ComponentModel.DataAnnotations;

namespace Equibles.Holdings.Data.Models;

public enum HoldingsReplayBatchPhase
{
    [Display(Name = "Conversions under way")]
    Open,

    [Display(Name = "Waiting for the replay to start")]
    Closed,

    [Display(Name = "Replaying the archives")]
    Replaying,

    [Display(Name = "Replayed")]
    Replayed,

    [Display(Name = "Expired without a replay")]
    Expired,
}
