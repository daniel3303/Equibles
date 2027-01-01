using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// The web host validates every registration when it is built, and it scans fewer assemblies than the
/// worker. A reader that needs a service only the worker finds keeps the whole site from starting.
/// </summary>
[Collection(WebHostCollection.Name)]
public class RegistrantGapReaderWebHostTests(WebHostFixture fixture)
{
    [Fact]
    public async Task GetNotice_ResolvedFromTheValidatedWebHost_Answers()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CO",
            Name: "Company",
            Cik: "0001000001"
        );
        await fixture.ResetAndSeedAsync(db =>
        {
            db.Add(issuer);
            return Task.CompletedTask;
        });
        await using var scope = fixture.Services.CreateAsyncScope();

        var reader = scope.ServiceProvider.GetRequiredService<RegistrantGapReader>();

        (await reader.GetNotice(issuer.Id)).Should().BeNull();
    }
}
