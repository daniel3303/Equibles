using System.Runtime.CompilerServices;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

public class SecFormsTests
{
    // The scraper asks EDGAR for a form by the type's display name and maps a filing back by the
    // same string, so each must resolve to exactly one catalog entry.
    [Fact]
    public void EveryForm_RoundTripsThroughItsEdgarFormString()
    {
        SecForms.All.Select(f => f.EdgarForm).Should().OnlyHaveUniqueItems();
        SecForms
            .All.Should()
            .OnlyContain(f =>
                SecForms.ForEdgarForm(f.EdgarForm) == f && SecForms.Find(f.Type) == f
            );
    }

    // An amendment stores as its own type; its original must be a catalog form of the same family,
    // spelled as EDGAR spells amendments.
    [Fact]
    public void EveryAmendment_NamesAnOriginalOfItsFamily()
    {
        foreach (var amendment in SecForms.All.Where(f => f.AmendmentOf != null))
        {
            var original = SecForms.Find(amendment.AmendmentOf);
            original.Should().NotBeNull(amendment.EdgarForm);
            original!.Family.Should().Be(amendment.Family, amendment.EdgarForm);
            amendment.EdgarForm.Should().Be(original.EdgarForm + "/A");
        }
    }

    // Every "/A" form is wired to its original, so a correction is never synced without lineage.
    [Fact]
    public void EveryAmendmentSpelling_DeclaresItsOriginal()
    {
        SecForms
            .All.Where(f => f.EdgarForm.EndsWith("/A", StringComparison.Ordinal))
            .Should()
            .OnlyContain(f => f.AmendmentOf != null);
    }

    // Syncing an amendment without its original leaves the correction with nothing to supersede.
    [Fact]
    public void SyncedByDefault_IncludesTheOriginalOfEverySyncedAmendment()
    {
        var synced = SecForms.SyncedByDefault.ToHashSet();
        SecForms
            .All.Where(f => f.AmendmentOf != null && synced.Contains(f.Type))
            .Should()
            .OnlyContain(f => synced.Contains(f.AmendmentOf));
    }

    // A synced filing's amendments are synced too, so a filing list carries the whole correction chain.
    [Fact]
    public void SyncedByDefault_IncludesTheAmendmentsOfEverySyncedDocumentForm()
    {
        var synced = SecForms.SyncedByDefault.ToHashSet();
        SecForms
            .All.Where(f => f.AmendmentOf != null && f.IsDocument && synced.Contains(f.AmendmentOf))
            .Should()
            .OnlyContain(f => synced.Contains(f.Type));
    }

    // A form a filing processor or a market-wide offering lane consumes becomes dataset rows, so
    // pickers must not offer it as a document.
    [Fact]
    public void IsDocument_IsExactlyTheFormsNoFilingProcessorOrOfferingLaneConsumes()
    {
        var types = typeof(IFilingProcessor).Assembly.GetTypes();
        var processors = types
            .Where(t =>
                typeof(IFilingProcessor).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface
            )
            .Select(t => (IFilingProcessor)RuntimeHelpers.GetUninitializedObject(t))
            .ToList();
        var lanes = types
            .Where(t => typeof(MarketWideOfferingLane).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (MarketWideOfferingLane)RuntimeHelpers.GetUninitializedObject(t))
            .ToList();

        processors.Should().NotBeEmpty();
        lanes.Should().NotBeEmpty();
        SecForms
            .All.Should()
            .OnlyContain(f =>
                f.IsDocument
                == !(
                    processors.Any(p => p.CanProcess(f.Type))
                    || lanes.Any(lane => lane.Reads(f.Type))
                )
            );
    }

    [Theory]
    [InlineData("10-KT", "TenKT", null)]
    [InlineData("10-KT/A", "TenKTa", "TenKT")]
    [InlineData("10-QT", "TenQT", null)]
    [InlineData("10-QT/A", "TenQTa", "TenQT")]
    public void ForEdgarForm_TransitionReport_RoundTripsWithItsOwnOriginal(
        string form,
        string stored,
        string original
    )
    {
        var entry = SecForms.ForEdgarForm(form);
        entry.Family.Should().Be(SecFormFamily.Transition);
        entry.Type.Value.Should().Be(stored);
        entry.Type.Should().BeSameAs(DocumentType.FromValue(stored));
        (entry.AmendmentOf?.Value).Should().Be(original);
        SecForms.ForEdgarForm(form + "X").Should().BeNull();
    }

    // Retired report forms can be asked for by name, and no default sync requests them.
    [Theory]
    [InlineData("10-K405", null)]
    [InlineData("10-K405/A", "10-K405")]
    [InlineData("10-KSB", null)]
    [InlineData("10-KSB/A", "10-KSB")]
    [InlineData("10-QSB", null)]
    [InlineData("10-QSB/A", "10-QSB")]
    public void ForEdgarForm_RetiredReport_IsKnownAndNotSyncedByDefault(
        string form,
        string original
    )
    {
        var entry = SecForms.ForEdgarForm(form);
        entry.EdgarForm.Should().Be(form);
        entry.Family.Should().Be(SecFormFamily.Periodic);
        (entry.AmendmentOf?.DisplayName).Should().Be(original);
        SecForms.SyncedByDefault.Should().NotContain(entry.Type);
    }

    [Theory]
    [InlineData("10-K")]
    [InlineData("SC TO-T/A")]
    [InlineData("DEFA14A")]
    [InlineData("NT 10-Q")]
    [InlineData("ARS")]
    [InlineData("424B4")]
    public void ForEdgarForm_ResolvesRealEdgarSpellings(string edgarForm)
    {
        SecForms.ForEdgarForm(edgarForm)!.EdgarForm.Should().Be(edgarForm);
    }

    // Recognized, so a deployment can ask for them; the live scraper's list does not grow by itself.
    [Theory]
    [InlineData("25")]
    [InlineData("15-12B")]
    [InlineData("15-12G")]
    [InlineData("15-15D")]
    public void ForEdgarForm_IssuerDeregistration_IsADocumentSyncedOnlyOnRequest(string form)
    {
        var original = SecForms.ForEdgarForm(form);
        var amendment = SecForms.ForEdgarForm(form + "/A");

        amendment.AmendmentOf.Should().Be(original.Type);
        foreach (var entry in new[] { original, amendment })
        {
            entry.Family.Should().Be(SecFormFamily.Deregistration);
            entry.IsDocument.Should().BeTrue();
            SecForms.SyncedByDefault.Should().NotContain(entry.Type);
        }
    }

    // EDGAR lists it under the issuer, but the exchange filed it, so it must resolve to no form.
    [Theory]
    [InlineData("25-NSE")]
    [InlineData("25-NSE/A")]
    public void ForEdgarForm_ExchangeFiledRemoval_IsNoFilingOfTheIssuer(string form)
    {
        SecForms.ForEdgarForm(form).Should().BeNull();
    }

    // Registered non-filing types (ESEF reports, commercial transcripts) are not EDGAR forms.
    [Fact]
    public void NonFilingTypes_AreNotEdgarForms()
    {
        SecForms.IsEdgar(DocumentType.EsefAnnualReport).Should().BeFalse();
        SecForms.IsEdgar(DocumentType.Other).Should().BeFalse();
        SecForms
            .IsEdgar(new DocumentType("EarningsCallTranscript", "Earnings Call"))
            .Should()
            .BeFalse();
        SecForms.ForEdgarForm("424B2").Should().BeNull();
    }
}
