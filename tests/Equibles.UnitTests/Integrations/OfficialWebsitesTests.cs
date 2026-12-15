using Equibles.Integrations.Wikidata.Models;

namespace Equibles.UnitTests.Integrations;

/// <summary>
/// Contract: <c>OfficialWebsites</c> reads the shortest URL as the company's own, unless it is
/// listed only in languages other than English while a site of the same name on another host is
/// listed in English or several languages; only a site that rule passes over is a localised
/// variant.
/// </summary>
public class OfficialWebsitesTests
{
    [Fact]
    public void ShortestIsAnotherCountrysSite_TheEnglishSiteOfTheSameNameWins()
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Equinor)
            .Preferred.Should()
            .Be("https://equinor.com");
    }

    [Fact]
    public void ShortestInSeveralLanguages_Stays()
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Siemens)
            .Preferred.Should()
            .Be("https://www.siemens.com/");
    }

    [Fact]
    public void UnlabelledSitesOfOtherNames_NeverDisplaceTheShortest()
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Buzzi)
            .Preferred.Should()
            .Be("https://www.buzzi.com");
    }

    [Fact]
    public void EnglishPageOfTheSameHost_NeverDisplacesTheShortest()
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Keihan)
            .Preferred.Should()
            .Be("https://www.keihan.co.jp/");
    }

    [Theory]
    [InlineData("https://equinor.ar", true)]
    [InlineData("http://www.equinor.ar/", true)]
    [InlineData("equinor.no", true)]
    [InlineData("https://equinor.ar/en", false)]
    [InlineData("https://www.equinor.com", false)]
    [InlineData("https://equinorstorage.de", false)]
    [InlineData("https://other.com", false)]
    [InlineData(null, false)]
    public void IsLocalizedVariant_OnlyASiteTheLanguageStepPassesOver(string website, bool variant)
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Equinor)
            .IsLocalizedVariant(website)
            .Should()
            .Be(variant);
    }

    [Fact]
    public void SiteAlsoListedWithoutALanguage_IsNoVariant()
    {
        OfficialWebsites
            .From([
                ("https://acme.de", "Q188"),
                ("https://www.acme.de/", null),
                ("https://acme.com", "Q1860"),
            ])
            .IsLocalizedVariant("https://acme.de")
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("https://www.buzzi.com")]
    [InlineData("https://www.buzziunicem.it")]
    public void NoEnglishSiteOfTheSameName_NamesNoVariant(string website)
    {
        OfficialWebsites
            .From(RecordedWikidataWebsites.Buzzi)
            .IsLocalizedVariant(website)
            .Should()
            .BeFalse();
    }
}
