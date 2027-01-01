using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>Fails one save of the archive progress, after the filings of its archive were written.</summary>
internal sealed class FailedArchiveProgressSave : SaveChangesInterceptor
{
    private int _saves;

    /// <summary>Which save of the progress fails, counted from one.</summary>
    public int At { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    ) =>
        eventData.Context.ChangeTracker.Entries<CusipArchiveRead>().Any() && ++_saves == At
            ? throw new InvalidOperationException("The progress could not be saved.")
            : base.SavingChangesAsync(eventData, result, cancellationToken);
}
