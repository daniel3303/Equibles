namespace Equibles.Web.ViewModels.Holdings;

public abstract class QuarterlySelectionViewModel
{
    public List<DateOnly> AvailableDates { get; set; } = [];
    public DateOnly SelectedDate { get; set; }
    public DateOnly? PreviousDate { get; set; }
    public bool IsCombinedAvailable { get; set; }
    public bool IsCombinedSelected { get; set; }

    // The newest quarter while the worker has not ranked it yet; never among AvailableDates.
    public DateOnly? PendingDate { get; set; }

    // The request named that quarter, so the page says so and shows no board.
    public bool IsPendingSelected { get; set; }
}
