using Equibles.Fred.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Data;

public class FredModuleConfiguration : Equibles.Data.IFinancialModule
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        builder.Entity<FredSeries>();
        builder.Entity<FredObservation>();
        builder.Entity<FredRelease>();
        builder.Entity<FredReleaseDate>();

        var figures = builder.Entity<FredForwardFigure>();
        figures.HasOne(f => f.FredRelease).WithMany().OnDelete(DeleteBehavior.Restrict);
        figures.HasOne(f => f.FredSeries).WithMany().OnDelete(DeleteBehavior.Restrict);
        figures
            .HasIndex(f => new
            {
                f.FredReleaseId,
                f.FredSeriesId,
                f.TargetPeriod,
                f.ReleaseStage,
                f.Kind,
                f.SourceKey,
                f.Measure,
                f.PublishedOn,
                f.EvidenceFingerprint,
                f.Value,
                f.Units,
                f.MatchesSeriesMeasureAndUnits,
                f.AnnouncementDate,
            })
            .HasDatabaseName(FredForwardFigure.IdentityIndex)
            .IsUnique()
            .AreNullsDistinct(false);
    }
}
