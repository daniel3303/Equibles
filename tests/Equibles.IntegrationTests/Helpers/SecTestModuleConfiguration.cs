using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Registers the non-vector Sec entities (Document, FailToDeliver, Form D, crowdfunding, N-CEN, NPORT) for InMemory tests.
/// The production <see cref="Equibles.Sec.Data.SecModuleConfiguration"/> also
/// registers Chunk and Embedding, which use pgvector's <c>Vector</c> type that
/// the EF Core InMemory provider cannot construct. We explicitly ignore those
/// navigation properties so EF Core does not auto-discover them.
/// </summary>
public class SecTestModuleConfiguration : Equibles.Data.IModuleConfiguration
{
    public void ConfigureEntities(ModelBuilder builder)
    {
        var docTypeConversion =
            new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<
                DocumentType,
                string
            >(v => v.Value, v => DocumentType.FromValue(v) ?? new DocumentType(v));

        builder.Entity<Document>(b =>
        {
            b.Property(e => e.DocumentType).HasConversion(docTypeConversion);
            b.Ignore(e => e.Chunks);
        });

        builder.Entity<SecArchiveDocument>();
        builder.Entity<SecSubmissionParty>().Property(party => party.Role).HasConversion<string>();
        builder.Entity<FailToDeliver>();
        builder.Entity<BackfillState>();
        builder.Entity<FundSeries>();
        builder.Entity<FormDFiling>();
        builder.Entity<FormDRelatedPerson>();
        builder.Entity<CrowdfundingOffering>(b =>
            b.Property(e => e.FormType).HasConversion(docTypeConversion)
        );
        builder.Entity<NCenFiling>();
        builder.Entity<NCenServiceProvider>();
        builder.Entity<NCenRegistrantReport>();
        builder.Entity<IssuerSecurityRegistration>();
        builder.Entity<NportFiling>();
        builder.Entity<NportHolding>();
        builder.Entity<NportDerivative>();
        builder.Entity<ProcessedNportFiling>();
        builder.Ignore<Chunk>();
        builder.Ignore<Embedding>();
    }
}
