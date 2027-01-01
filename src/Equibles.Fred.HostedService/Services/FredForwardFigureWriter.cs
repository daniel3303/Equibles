using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Models;
using Equibles.Fred.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.Fred.HostedService.Services;

internal sealed class FredForwardFigureWriter(IServiceScopeFactory scopeFactory)
    : IFredForwardFigureWriter
{
    public async Task Write(ForwardFigureInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.SourceKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Units);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.EvidenceFingerprint);
        if (!Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.Measure))
            throw new ArgumentException(
                "The figure must have a defined kind and measure.",
                nameof(input)
            );

        // A duplicate rolls back this insert alone, leaving the caller's pending writes untouched.
        await using var scope = scopeFactory.CreateAsyncScope();
        var repository = new FredForwardFigureRepository(
            scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>()
        );
        var country = await repository
            .GetSeriesReleaseCountry(input.FredReleaseId, input.FredSeriesId)
            .SingleOrDefaultAsync(cancellationToken);
        if (country == null)
            throw new ArgumentException("The series must belong to the release.", nameof(input));

        var figure = new FredForwardFigure
        {
            FredReleaseId = input.FredReleaseId,
            FredSeriesId = input.FredSeriesId,
            TargetPeriod = input.TargetPeriod,
            ReleaseStage = string.IsNullOrWhiteSpace(input.ReleaseStage)
                ? null
                : input.ReleaseStage,
            Kind = input.Kind,
            SourceKey = input.SourceKey,
            Measure = input.Measure,
            Value = input.Value,
            Units = input.Units,
            MatchesSeriesMeasureAndUnits = input.MatchesSeriesMeasureAndUnits,
            PublishedOn = input.PublishedOn,
            ReadAt = input.ReadAt.ToUniversalTime(),
            AnnouncementDate = input.AnnouncementDate,
            Retrospective =
                input.Retrospective
                || !ForwardFigureCutoff.IsBefore(
                    input.PublishedOn,
                    input.ReadAt,
                    input.AnnouncementDate,
                    country
                ),
            EvidenceFingerprint = input.EvidenceFingerprint,
        };
        try
        {
            await repository.Append(figure, cancellationToken);
        }
        catch (DbUpdateException ex)
            when (ex.InnerException
                    is PostgresException
                    {
                        SqlState: PostgresErrorCodes.UniqueViolation,
                        ConstraintName: FredForwardFigure.IdentityIndex,
                    }
            )
        {
            // Concurrent readers of the same evidence may both reach the insert.
        }
    }
}
