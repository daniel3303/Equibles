using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Equibles.UnitTests.Sec;

/// <summary>The statements as filed, for a test whose reader takes them beside the facts.</summary>
internal sealed class ReportedStatementsTestModuleConfiguration : IModuleConfiguration
{
    public void ConfigureEntities(ModelBuilder builder) =>
        builder
            .Entity<ReportedFinancialStatement>()
            .Property(e => e.Form)
            .HasConversion(
                new ValueConverter<DocumentType, string>(
                    v => v.Value,
                    v => DocumentType.FromValue(v) ?? new DocumentType(v)
                )
            );
}
