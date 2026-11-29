using System.IO.Compression;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.GovernmentContracts.Data;
using Equibles.GovernmentContracts.Data.Models;
using Equibles.GovernmentContracts.HostedService.Services;
using Equibles.GovernmentContracts.Repositories;
using Equibles.Integrations.GovernmentContracts.Contracts;
using Equibles.Integrations.GovernmentContracts.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

// Driven by the recorded Treasury download of 15 October 2024: IBM, ATI Government Solutions and Booz Allen
// Hamilton as prime contractors, with Strategic Technology Partners (two reports), Coforma and Kforce under them.
public class GovernmentSubcontractsImportServiceTests
{
    private static readonly InMemoryDatabaseRoot Databases = new();
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private const string File2025 = "All_Contracts_Subawards_2025.zip";
    private const string FileAddress =
        "https://files.usaspending.gov/generated_downloads/" + File2025;
    private const string Ibm = "VV9KH3L99VE3";
    private const string BoozAllen = "JCBMLGPE6Z71";
    private const string Kforce = "D63QRUCLRHY9";

    [Fact]
    public async Task A_requested_download_is_waited_for_across_cycles_and_restarts_then_read_once()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        var clock = new Clock(Start);
        var client = Client();
        client
            .GetDownloadStatus(File2025, Arg.Any<CancellationToken>())
            .Returns(Status("running"), Status("running"), Status(UsaSpendingDownload.Finished));

        await Service(options, client, clock).Import(CancellationToken.None);
        using (var requested = NewContext(options))
            requested.Set<GovernmentSubcontract>().Should().BeEmpty();
        // A new service each cycle: the request must survive a worker restart.
        await Service(options, client, clock).Import(CancellationToken.None);
        await Service(options, client, clock).Import(CancellationToken.None);
        await Service(options, client, clock).Import(CancellationToken.None);

        await client
            .Received(1)
            .RequestSubawardDownload(
                new DateOnly(2024, 10, 1),
                new DateOnly(2025, 1, 15),
                Arg.Any<CancellationToken>()
            );
        using var context = NewContext(options);
        var pairs = context.Set<GovernmentSubcontract>().AsNoTracking().ToList();
        pairs.Should().HaveCount(3).And.OnlyContain(pair => pair.FiscalYear == 2025);
        var programmers = pairs.Single(pair => pair.PrimeUei == Ibm);
        programmers.SubcontractorName.Should().Be("STRATEGIC TECHNOLOGY PARTNERS LLC");
        programmers.ReportCount.Should().Be(2);
        programmers.LastActionDate.Should().Be(new DateOnly(2024, 10, 15));
        programmers
            .LatestPrimeAwardKey.Should()
            .Be("CONT_AWD_2032H523F00284_2050_47QTCK18D0014_4732");
        programmers.LatestAwardingAgency.Should().Be("Department of the Treasury (TREAS)");
        var scan = context
            .Set<GovernmentSubcontractScan>()
            .AsNoTracking()
            .Single(s => s.FiscalYear == 2025);
        scan.ReportCount.Should().Be(4);
        scan.ImportedAt.Should().Be(Start.UtcDateTime);
    }

    [Fact]
    public async Task Parties_are_linked_to_listed_companies_once_their_profiles_are_read()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var client = Client();
        client
            .GetRecipientProfileByUei(BoozAllen, Arg.Any<CancellationToken>())
            .Returns(
                new UsaSpendingRecipientProfile
                {
                    RecipientId = "booz-C",
                    Name = "BOOZ ALLEN HAMILTON INC.",
                    Uei = BoozAllen,
                    ParentId = "booz-P",
                    ParentName = "BOOZ ALLEN HAMILTON HOLDING CORPORATION",
                    ParentUei = "HOLDING00001",
                }
            );

        await ImportYear(options, client, new Clock(Start));

        using var context = NewContext(options);
        var pairs = context.Set<GovernmentSubcontract>().AsNoTracking().ToList();
        // The prime contractor through its registered parent, the subcontractor by its own name.
        var staffing = pairs.Single(pair => pair.SubcontractorUei == Kforce);
        staffing.PrimeEquityIssuerId.Should().Be(companies.BoozAllen);
        staffing.SubcontractorEquityIssuerId.Should().Be(companies.Kforce);
        var programmers = pairs.Single(pair => pair.PrimeUei == Ibm);
        programmers.PrimeEquityIssuerId.Should().Be(companies.Ibm);
        programmers
            .SubcontractorEquityIssuerId.Should()
            .BeNull("a private company stays a named party");
        var prime = context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == BoozAllen);
        prime.Match.Should().Be(GovernmentSubcontractPartyMatch.Parent);
        prime.ParentNames.Should().Be("BOOZ ALLEN HAMILTON HOLDING CORPORATION");
        prime.MatchingVersion.Should().Be(SubcontractPartyResolver.MatchingVersion);
    }

    [Fact]
    public async Task A_profile_that_cannot_be_read_leaves_the_party_unlinked_and_is_tried_again_later()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var clock = new Clock(Start);
        var client = Client();
        client
            .GetRecipientProfileByUei(Kforce, Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Bad gateway"));

        await ImportYear(options, client, clock);

        using (var context = NewContext(options))
        {
            // Its name is a listed company's, but nothing has said who owns it yet.
            var party = context
                .Set<GovernmentSubcontractParty>()
                .AsNoTracking()
                .Single(p => p.Uei == Kforce);
            party.EquityIssuerId.Should().BeNull();
            party.ProfileReadAt.Should().BeNull();
            party.ProfileFailedAt.Should().Be(Start.UtcDateTime);
        }

        client
            .GetRecipientProfileByUei(Kforce, Arg.Any<CancellationToken>())
            .Returns((UsaSpendingRecipientProfile)null);
        clock.Now = Start.AddDays(1);
        await Service(options, client, clock).Import(CancellationToken.None);
        await client.Received(1).GetRecipientProfileByUei(Kforce, Arg.Any<CancellationToken>());

        clock.Now = Start.AddDays(GovernmentSubcontractsImportService.FailedProfileRetryDays + 1);
        await Service(options, client, clock).Import(CancellationToken.None);

        using var later = NewContext(options);
        later
            .Set<GovernmentSubcontract>()
            .AsNoTracking()
            .Single(pair => pair.SubcontractorUei == Kforce)
            .SubcontractorEquityIssuerId.Should()
            .Be(companies.Kforce);
    }

    [Fact]
    public async Task Profiles_that_always_fail_stop_one_cycle_and_never_the_ones_after_it()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        var client = Client();
        // The first four parties asked for fail every time they are asked for; the others have no recipient.
        var failing = new HashSet<string>();
        client
            .GetRecipientProfileByUei(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var uei = call.Arg<string>();
                if (failing.Count <= GovernmentSubcontractsImportService.MaxProfileFailuresInARow)
                    failing.Add(uei);
                return failing.Contains(uei)
                    ? throw new HttpRequestException("Bad gateway")
                    : Task.FromResult<UsaSpendingRecipientProfile>(null);
            });
        var clock = new Clock(Start);
        await Service(options, client, clock).Import(CancellationToken.None);

        var cycle = () => Service(options, client, clock).Import(CancellationToken.None);

        await cycle.Should().ThrowAsync<HttpRequestException>();
        await client
            .Received(GovernmentSubcontractsImportService.MaxProfileFailuresInARow + 1)
            .GetRecipientProfileByUei(Arg.Any<string>(), Arg.Any<CancellationToken>());

        await cycle.Should().NotThrowAsync("the parties that failed wait out their retry");

        using var context = NewContext(options);
        var parties = context.Set<GovernmentSubcontractParty>().AsNoTracking().ToList();
        parties.Should().HaveCount(6);
        parties
            .Where(party => failing.Contains(party.Uei))
            .Should()
            .HaveCount(4)
            .And.OnlyContain(party =>
                party.ProfileFailedAt == Start.UtcDateTime && party.ProfileReadAt == null
            );
        parties
            .Where(party => !failing.Contains(party.Uei))
            .Should()
            .OnlyContain(party => party.ProfileReadAt != null, "the reading went on past them");
    }

    // Reading a cycle's parties takes hours and every deploy restarts the worker part-way.
    [Fact]
    public async Task A_cycle_stopped_part_way_keeps_the_links_of_the_profiles_it_saved()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        var client = Client();
        // The sixth party's profile is being read when the worker is told to stop.
        var asked = 0;
        client
            .GetRecipientProfileByUei(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++asked < 6
                    ? Task.FromResult<UsaSpendingRecipientProfile>(null)
                    : throw new OperationCanceledException()
            );
        var clock = new Clock(Start);
        await Service(options, client, clock).Import(CancellationToken.None);
        var service = Service(options, client, clock);
        service.ProfileBatchSize = 2;

        var cycle = () => service.Import(CancellationToken.None);

        await cycle.Should().ThrowAsync<OperationCanceledException>();
        using var context = NewContext(options);
        var read = context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Where(party => party.ProfileReadAt != null)
            .ToList();
        read.Should().HaveCount(4, "two batches of two were saved; the fifth reading was not");
        read.Should()
            .OnlyContain(party =>
                party.MatchingVersion == SubcontractPartyResolver.MatchingVersion
            );
        var linked = read.Where(party => party.EquityIssuerId != null).ToList();
        linked.Should().NotBeEmpty("only three of the six parties are private");
        foreach (var party in linked)
            context
                .Set<GovernmentSubcontract>()
                .AsNoTracking()
                .Where(pair => pair.PrimeUei == party.Uei || pair.SubcontractorUei == party.Uei)
                .ToList()
                .Should()
                .OnlyContain(pair =>
                    (
                        pair.PrimeUei == party.Uei
                            ? pair.PrimeEquityIssuerId
                            : pair.SubcontractorEquityIssuerId
                    ) == party.EquityIssuerId
                );
    }

    [Fact]
    public async Task A_reading_stored_by_a_stopped_cycle_is_linked_before_another_profile_is_read()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var client = Client();
        client
            .GetRecipientProfileByUei(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<UsaSpendingRecipientProfile>>(_ =>
                throw new OperationCanceledException()
            );
        var clock = new Clock(Start);
        await Service(options, client, clock).Import(CancellationToken.None);
        var stopped = () => Service(options, client, clock).Import(CancellationToken.None);
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        // What a cycle left behind when it stopped between saving a reading and deciding it.
        using (var seeded = NewContext(options))
        {
            seeded
                .Set<GovernmentSubcontractParty>()
                .Single(party => party.Uei == Kforce)
                .ProfileReadAt = Start.UtcDateTime;
            seeded.SaveChanges();
        }

        await stopped.Should().ThrowAsync<OperationCanceledException>();

        using var context = NewContext(options);
        var kforce = context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(party => party.Uei == Kforce);
        kforce.EquityIssuerId.Should().Be(companies.Kforce);
        kforce.Match.Should().Be(GovernmentSubcontractPartyMatch.OwnName);
        context
            .Set<GovernmentSubcontract>()
            .AsNoTracking()
            .Single(pair => pair.SubcontractorUei == Kforce)
            .SubcontractorEquityIssuerId.Should()
            .Be(companies.Kforce);
    }

    [Fact]
    public async Task Failures_between_profiles_that_read_never_stop_the_cycle()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        var client = Client();
        // Four of six fail, never more than two one after another.
        var asked = 0;
        client
            .GetRecipientProfileByUei(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ++asked % 3 == 0
                    ? Task.FromResult<UsaSpendingRecipientProfile>(null)
                    : throw new HttpRequestException("Bad gateway")
            );

        await ImportYear(options, client, new Clock(Start));

        using var context = NewContext(options);
        var parties = context.Set<GovernmentSubcontractParty>().AsNoTracking().ToList();
        parties.Count(party => party.ProfileFailedAt != null).Should().Be(4);
        parties.Count(party => party.ProfileReadAt != null).Should().Be(2);
    }

    [Theory]
    // The real header with no report under it, and an export that lost a column the import reads.
    [InlineData(null)]
    [InlineData("subawardee_uei")]
    public async Task A_broken_download_keeps_the_stored_year_and_is_reported(string lostColumn)
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        var clock = new Clock(Start);
        await ImportYear(options, Client(), clock);

        var broken = Client(archive: HeaderOnlyArchive(lostColumn));
        clock.Now = Start.Add(GovernmentSubcontractsImportService.RefreshInterval).AddHours(1);
        await DrainOlderYears(options, broken, clock);

        using var context = NewContext(options);
        context.Set<GovernmentSubcontract>().AsNoTracking().Should().HaveCount(3);
        var scan = context
            .Set<GovernmentSubcontractScan>()
            .AsNoTracking()
            .Single(s => s.FiscalYear == 2025);
        scan.PendingFileName.Should().BeNull();
        scan.ImportedAt.Should().Be(Start.UtcDateTime, "the broken download was not read");
        context
            .Set<Error>()
            .AsNoTracking()
            .Should()
            .Contain(error => error.Message.Contains("2025"));
    }

    [Theory]
    // USAspending no longer answers for the request, answers with something that is no download,
    // or the finished file can no longer be fetched.
    [InlineData("status", typeof(HttpRequestException))]
    [InlineData("status", typeof(InvalidDataException))]
    [InlineData("file", typeof(HttpRequestException))]
    public async Task A_download_that_keeps_failing_never_stops_the_parties_being_read_and_is_dropped_after_a_day(
        string step,
        Type failure
    )
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var clock = new Clock(Start);
        await ImportYear(options, Client(), clock);

        var failing = Client();
        var thrown = (Exception)Activator.CreateInstance(failure, "Not a download");
        if (step == "status")
            failing.GetDownloadStatus(File2025, Arg.Any<CancellationToken>()).ThrowsAsync(thrown);
        else
            failing
                .DownloadFile(FileAddress, Arg.Any<Stream>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(thrown);
        // A week on, the next fiscal year is requested; that request is the one that then fails.
        clock.Now = Start.Add(GovernmentSubcontractsImportService.RefreshInterval).AddHours(1);
        await Service(options, failing, clock).Import(CancellationToken.None);
        using (var context = NewContext(options))
        {
            // One party's profile is due a reading while the download is failing.
            var kforce = context
                .Set<GovernmentSubcontractParty>()
                .Single(party => party.Uei == Kforce);
            kforce.ProfileReadAt = null;
            kforce.EquityIssuerId = null;
            kforce.Match = GovernmentSubcontractPartyMatch.None;
            context
                .Set<GovernmentSubcontract>()
                .Single(pair => pair.SubcontractorUei == Kforce)
                .SubcontractorEquityIssuerId = null;
            context.SaveChanges();
        }

        var cycle = () => Service(options, failing, clock).Import(CancellationToken.None);

        (await cycle.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(thrown);
        using (var context = NewContext(options))
        {
            context
                .Set<GovernmentSubcontract>()
                .AsNoTracking()
                .Single(pair => pair.SubcontractorUei == Kforce)
                .SubcontractorEquityIssuerId.Should()
                .Be(
                    companies.Kforce,
                    "the stored parties are read and decided whatever the download does"
                );
            context
                .Set<GovernmentSubcontractScan>()
                .AsNoTracking()
                .Should()
                .Contain(scan => scan.PendingFileName != null);
        }

        clock.Now = clock.Now.Add(GovernmentSubcontractsImportService.MaxGeneration).AddHours(1);
        (await cycle.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(thrown);

        using var later = NewContext(options);
        later
            .Set<GovernmentSubcontractScan>()
            .AsNoTracking()
            .Should()
            .OnlyContain(
                scan => scan.PendingFileName == null,
                "a request that cannot be read is dropped, not retried for good"
            );
    }

    [Fact]
    public async Task A_parent_only_an_earlier_fiscal_year_named_stops_counting_against_a_party()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        using (var seed = NewContext(options))
        {
            // Stored from fiscal year 2024, when the reports named another parent for it.
            seed.Add(
                new GovernmentSubcontractParty
                {
                    Uei = Kforce,
                    Name = "KFORCE INC.",
                    NameAsOf = new DateOnly(2024, 3, 2),
                    CountryCode = "USA",
                    ReportedParentNames = "INTERNATIONAL BUSINESS MACHINES CORPORATION",
                }
            );
            seed.SaveChanges();
        }

        await ImportYear(options, Client(), new Clock(Start));

        using var context = NewContext(options);
        var party = context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == Kforce);
        party.ReportedParentNames.Should().Be("KFORCE INC.");
        party.Match.Should().Be(GovernmentSubcontractPartyMatch.OwnName);
    }

    [Fact]
    public async Task A_pair_no_longer_reported_goes_when_the_year_is_read_again()
    {
        var options = NewDbOptions();
        SeedCompanies(options);
        using (var seed = NewContext(options))
        {
            seed.Add(
                new GovernmentSubcontract
                {
                    FiscalYear = 2025,
                    PrimeUei = Ibm,
                    PrimeName = "INTERNATIONAL BUSINESS MACHINES CORPORATION",
                    SubcontractorUei = "WITHDRAWN001",
                    SubcontractorName = "Withdrawn Report LLC",
                    ReportCount = 1,
                    FirstActionDate = new DateOnly(2024, 10, 2),
                    LastActionDate = new DateOnly(2024, 10, 2),
                }
            );
            // The same pair in an earlier year belongs to that year's download.
            seed.Add(
                new GovernmentSubcontract
                {
                    FiscalYear = 2024,
                    PrimeUei = Ibm,
                    PrimeName = "INTERNATIONAL BUSINESS MACHINES CORPORATION",
                    SubcontractorUei = "WITHDRAWN001",
                    SubcontractorName = "Withdrawn Report LLC",
                    ReportCount = 1,
                    FirstActionDate = new DateOnly(2024, 3, 2),
                    LastActionDate = new DateOnly(2024, 3, 2),
                }
            );
            seed.SaveChanges();
        }

        await ImportYear(options, Client(), new Clock(Start));

        using var context = NewContext(options);
        var pairs = context.Set<GovernmentSubcontract>().AsNoTracking().ToList();
        pairs.Where(pair => pair.FiscalYear == 2025).Should().HaveCount(3);
        pairs.Should().ContainSingle(pair => pair.FiscalYear == 2024);
    }

    [Fact]
    public void A_profile_listing_the_party_as_its_own_parent_adds_names_not_an_owner()
    {
        var party = new GovernmentSubcontractParty { Uei = Kforce, Name = "KFORCE INC." };

        GovernmentSubcontractsImportService.Record(
            party,
            new UsaSpendingRecipientProfile
            {
                RecipientId = "kforce-C",
                Name = "KFORCE INC",
                Uei = Kforce,
                ParentId = "kforce-P",
                ParentName = "ROMAC INTERNATIONAL INC",
                ParentUei = Kforce,
            },
            Start.UtcDateTime
        );

        party.ProfileNames.Should().Be("KFORCE INC\nROMAC INTERNATIONAL INC");
        party.ParentNames.Should().BeNull();
        party.ProfileReadAt.Should().Be(Start.UtcDateTime);
    }

    // Booz Allen Hamilton Inc. is linked through SAM's owner, Booz Allen Hamilton Holding; its 10-K lists the party.
    // The list is read at the start of the cycle after the profile that names the owner: cycles three on.
    [Fact]
    public async Task An_owner_link_is_the_company_itself_once_the_owners_annual_report_lists_the_party()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var report = SeedAnnualReport(options, companies.BoozAllen);
        var client = OwnedBoozAllen();
        var sec = Sec(IndexPage("miller-industries-10k-0001104659-26-023486"), BoozAllenList);
        var clock = new Clock(Start);

        await ImportYear(options, client, clock, sec);
        // Later cycles find the report looked at and ask EDGAR for nothing.
        await Service(options, client, clock, sec).Import(CancellationToken.None);

        using var context = NewContext(options);
        var prime = context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == BoozAllen);
        prime.Match.Should().Be(GovernmentSubcontractPartyMatch.ListedSubsidiary);
        prime.EquityIssuerId.Should().Be(companies.BoozAllen);
        // Only the list's own row is written; the filing's other exhibits are left to the lane that captures them.
        var exhibit = context
            .Set<SecFilingArtifact>()
            .AsNoTracking()
            .Should()
            .ContainSingle()
            .Which;
        exhibit.Type.Should().Be("EX-21");
        exhibit.DocumentId.Should().Be(report);
        exhibit.CaptureStatus.Should().Be(SecFilingArtifactCaptureStatus.TextCaptured);
        exhibit
            .SourceUrl.Should()
            .Be(
                "https://www.sec.gov/Archives/edgar/data/BAH/000144364624000080/mlr-20251231xex21.htm"
            );
        var check = context.Set<GovernmentSubcontractOwnerList>().AsNoTracking().Single();
        (check.CheckedDocumentId, check.ListArtifactId, check.ListFiledOn)
            .Should()
            .Be((report, exhibit.Id, new DateOnly(2024, 5, 24)));
        await sec.Received(1)
            .GetFilingIndexPage("BAH", "0001443646-24-000080", Arg.Any<CancellationToken>());
        await sec.Received(1)
            .GetDocumentFileBytes(
                "BAH",
                "0001443646-24-000080",
                "mlr-20251231xex21.htm",
                Arg.Any<CancellationToken>()
            );
    }

    // The cycle still decides every party, so a company renamed in the directory loses its link, and a
    // confirmed subsidiary whose profile is read again keeps its confirmation.
    [Fact]
    public async Task A_cycle_that_cannot_load_the_lists_leaves_confirmed_subsidiaries_as_they_are()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        SeedAnnualReport(options, companies.BoozAllen);
        var client = OwnedBoozAllen();
        var sec = Sec(IndexPage("miller-industries-10k-0001104659-26-023486"), BoozAllenList);
        var clock = new Clock(Start);
        await ImportYear(options, client, clock, sec);
        await Service(options, client, clock, sec).Import(CancellationToken.None);
        using (var context = NewContext(options))
        {
            context
                .Set<GovernmentSubcontractParty>()
                .AsNoTracking()
                .Single(p => p.Uei == Kforce)
                .EquityIssuerId.Should()
                .Be(companies.Kforce);
            var kforce = context
                .Set<Equibles.CommonStocks.Data.Models.EquityIssuer>()
                .Single(issuer => issuer.Id == companies.Kforce);
            kforce.Name = "Kforce Staffing Holdings Inc";
            context.SaveChanges();
        }

        // No profile is due yet: only the cycle's decision of every stored party can see the rename.
        await Service(options, client, clock, sec, scopes => new UnloadableLists(scopes, sec))
            .Import(CancellationToken.None);
        using (var context = NewContext(options))
        {
            var parties = context.Set<GovernmentSubcontractParty>().AsNoTracking().ToList();
            parties.Single(p => p.Uei == Kforce).EquityIssuerId.Should().BeNull();
            parties
                .Single(p => p.Uei == BoozAllen)
                .Match.Should()
                .Be(GovernmentSubcontractPartyMatch.ListedSubsidiary);
        }

        clock.Now = Start.AddDays(GovernmentSubcontractsImportService.ProfileStalenessDays + 1);
        await Service(options, client, clock, sec, scopes => new UnloadableLists(scopes, sec))
            .Import(CancellationToken.None);

        using var after = NewContext(options);
        var boozAllen = after
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == BoozAllen);
        boozAllen
            .ProfileReadAt.Should()
            .Be(clock.Now.UtcDateTime, "the profile was read again in that cycle");
        boozAllen.Match.Should().Be(GovernmentSubcontractPartyMatch.ListedSubsidiary);
    }

    private sealed class UnloadableLists(IServiceScopeFactory scopes, ISecEdgarClient sec)
        : SubsidiaryListCapture(scopes, sec)
    {
        public override Task<Dictionary<Guid, SubsidiaryList>> Load(
            DateTime now,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("The owner lists table is not there");
    }

    [Fact]
    public async Task A_report_without_a_list_leaves_the_owner_link_unconfirmed_and_is_not_asked_for_again()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        SeedAnnualReport(options, companies.BoozAllen);
        var client = OwnedBoozAllen();
        // A 10-K whose index carries no EX-21 (this page's list is a 20-F's Exhibit 8).
        var sec = Sec(IndexPage("sk-telecom-20f-0001193125-26-188763"), BoozAllenList);
        var clock = new Clock(Start);

        await ImportYear(options, client, clock, sec);
        await Service(options, client, clock, sec).Import(CancellationToken.None);

        using var context = NewContext(options);
        context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == BoozAllen)
            .Match.Should()
            .Be(GovernmentSubcontractPartyMatch.Parent);
        context.Set<SecFilingArtifact>().Should().BeEmpty();
        context
            .Set<GovernmentSubcontractOwnerList>()
            .AsNoTracking()
            .Single()
            .ListArtifactId.Should()
            .BeNull();
        await sec.Received(1)
            .GetFilingIndexPage("BAH", "0001443646-24-000080", Arg.Any<CancellationToken>());
        await sec.DidNotReceiveWithAnyArgs()
            .GetDocumentFileBytes(default, default, default, default);
    }

    // A refused request, a timeout (the client's own, not ours) and one filing's odd accession number alike:
    // none stops the cycle, and none is taken for an answer about the list.
    [Theory]
    [InlineData("refused")]
    [InlineData("timeout")]
    [InlineData("odd filing")]
    public async Task A_list_that_cannot_be_read_leaves_the_link_unconfirmed_and_waits_before_it_is_asked_for_again(
        string failure
    )
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        SeedAnnualReport(options, companies.BoozAllen);
        var client = OwnedBoozAllen();
        var sec = Substitute.For<ISecEdgarClient>();
        sec.GetFilingIndexPage(default, default, default)
            .ReturnsForAnyArgs(
                Task.FromException<string>(
                    failure switch
                    {
                        "refused" => new HttpRequestException("Request Rate Threshold Exceeded"),
                        "timeout" => new TaskCanceledException(
                            "The request was canceled due to the configured HttpClient.Timeout"
                        ),
                        _ => new ArgumentException(
                            "'0001443646-24-00008' is not an accession number"
                        ),
                    }
                )
            );
        var clock = new Clock(Start);

        await ImportYear(options, client, clock, sec);
        await Service(options, client, clock, sec).Import(CancellationToken.None);

        using (var context = NewContext(options))
        {
            context
                .Set<GovernmentSubcontractParty>()
                .AsNoTracking()
                .Single(p => p.Uei == BoozAllen)
                .Match.Should()
                .Be(
                    GovernmentSubcontractPartyMatch.Parent,
                    "a refused request is no answer about the list"
                );
            context
                .Set<GovernmentSubcontractOwnerList>()
                .AsNoTracking()
                .Single()
                .CheckedDocumentId.Should()
                .BeNull();
        }
        await sec.ReceivedWithAnyArgs(1).GetFilingIndexPage(default, default, default);

        clock.Now = Start.AddDays(SubsidiaryListCapture.FailedRetryDays + 1);
        await Service(options, client, clock, sec).Import(CancellationToken.None);
        await sec.ReceivedWithAnyArgs(2).GetFilingIndexPage(default, default, default);
    }

    [Fact]
    public async Task An_exhibit_row_the_filing_already_has_is_read_in_place_without_the_index()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        var report = SeedAnnualReport(options, companies.BoozAllen);
        using (var seed = NewContext(options))
        {
            seed.Add(
                new SecFilingArtifact
                {
                    DocumentId = report,
                    FileName = "bah-ex21.htm",
                    Type = "EX-21.1",
                    SourceUrl =
                        "https://www.sec.gov/Archives/edgar/data/BAH/000144364624000080/bah-ex21.htm",
                    CaptureStatus = SecFilingArtifactCaptureStatus.MetadataOnly,
                }
            );
            seed.SaveChanges();
        }
        var client = OwnedBoozAllen();
        var sec = Substitute.For<ISecEdgarClient>();
        sec.GetDocumentFileBytes(
                "BAH",
                "0001443646-24-000080",
                "bah-ex21.htm",
                Arg.Any<CancellationToken>()
            )
            .Returns(BoozAllenList);

        var clock = new Clock(Start);
        await ImportYear(options, client, clock, sec);
        await Service(options, client, clock, sec).Import(CancellationToken.None);

        using var context = NewContext(options);
        context
            .Set<GovernmentSubcontractParty>()
            .AsNoTracking()
            .Single(p => p.Uei == BoozAllen)
            .Match.Should()
            .Be(GovernmentSubcontractPartyMatch.ListedSubsidiary);
        context
            .Set<SecFilingArtifact>()
            .AsNoTracking()
            .Should()
            .ContainSingle()
            .Which.CaptureStatus.Should()
            .Be(SecFilingArtifactCaptureStatus.TextCaptured);
        await sec.DidNotReceiveWithAnyArgs().GetFilingIndexPage(default, default, default);
    }

    [Fact]
    public async Task An_amended_report_is_not_the_years_annual_report()
    {
        var options = NewDbOptions();
        var companies = SeedCompanies(options);
        SeedAnnualReport(options, companies.BoozAllen, DocumentType.TenKa);
        var sec = Sec(IndexPage("miller-industries-10k-0001104659-26-023486"), BoozAllenList);

        var client = OwnedBoozAllen();
        var clock = new Clock(Start);
        await ImportYear(options, client, clock, sec);
        await Service(options, client, clock, sec).Import(CancellationToken.None);

        using (var context = NewContext(options))
            context
                .Set<GovernmentSubcontractParty>()
                .AsNoTracking()
                .Single(p => p.Uei == BoozAllen)
                .Match.Should()
                .Be(GovernmentSubcontractPartyMatch.Parent, "the owner link stands, unconfirmed");
        await sec.DidNotReceiveWithAnyArgs().GetFilingIndexPage(default, default, default);
    }

    private static readonly byte[] BoozAllenList = System.Text.Encoding.UTF8.GetBytes(
        "<html><body><p>SUBSIDIARIES OF BOOZ ALLEN HAMILTON HOLDING CORPORATION</p><table>"
            + "<tr><td>Booz Allen Hamilton Inc.</td><td>Delaware</td></tr>"
            + "<tr><td>Booz Allen Hamilton Engineering Services, LLC</td><td>Delaware</td></tr></table></body></html>"
    );

    // Booz Allen Hamilton Inc., whose recipient profile names its registered owner.
    private static IUsaSpendingClient OwnedBoozAllen()
    {
        var client = Client();
        client
            .GetRecipientProfileByUei(BoozAllen, Arg.Any<CancellationToken>())
            .Returns(
                new UsaSpendingRecipientProfile
                {
                    RecipientId = "booz-C",
                    Name = "BOOZ ALLEN HAMILTON INC.",
                    Uei = BoozAllen,
                    ParentId = "booz-P",
                    ParentName = "BOOZ ALLEN HAMILTON HOLDING CORPORATION",
                    ParentUei = "HOLDING00001",
                }
            );
        return client;
    }

    private static ISecEdgarClient Sec(string indexPage, byte[] exhibit)
    {
        var sec = Substitute.For<ISecEdgarClient>();
        sec.GetFilingIndexPage(default, default, default).ReturnsForAnyArgs(indexPage);
        sec.GetDocumentFileBytes(default, default, default, default).ReturnsForAnyArgs(exhibit);
        return sec;
    }

    private static string IndexPage(string name) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", $"edgar-index-{name}.htm")
        );

    private static Guid SeedAnnualReport(
        DbContextOptions<EquiblesFinancialDbContext> options,
        Guid issuerId,
        DocumentType type = null
    )
    {
        using var seed = NewContext(options);
        var document = new Document
        {
            EquityIssuerId = issuerId,
            ContentId = Guid.NewGuid(),
            DocumentType = type ?? DocumentType.TenK,
            ReportingDate = new DateOnly(2024, 5, 24),
            ReportingForDate = new DateOnly(2024, 3, 31),
            AccessionNumber = "0001443646-24-000080",
            SourceUrl =
                "https://www.sec.gov/Archives/edgar/data/BAH/000144364624000080/bah-20240331.htm",
        };
        seed.Add(document);
        seed.SaveChanges();
        return document.Id;
    }

    // The first cycle requests fiscal year 2025, the second reads it and the profiles, and decides.
    private static async Task ImportYear(
        DbContextOptions<EquiblesFinancialDbContext> options,
        IUsaSpendingClient client,
        Clock clock,
        ISecEdgarClient sec = null
    )
    {
        await Service(options, client, clock, sec).Import(CancellationToken.None);
        await Service(options, client, clock, sec).Import(CancellationToken.None);
    }

    // Runs cycles until no download is pending: each request is answered as finished on the next cycle.
    private static async Task DrainOlderYears(
        DbContextOptions<EquiblesFinancialDbContext> options,
        IUsaSpendingClient client,
        Clock clock
    )
    {
        for (var cycle = 0; cycle < 8; cycle++)
            await Service(options, client, clock).Import(CancellationToken.None);
    }

    private static UsaSpendingDownload Status(string status) =>
        new()
        {
            FileName = File2025,
            FileUrl = FileAddress,
            Status = status,
        };

    private static IUsaSpendingClient Client(byte[] archive = null)
    {
        archive ??= File.ReadAllBytes(Fixture);
        var client = Substitute.For<IUsaSpendingClient>();
        client
            .RequestSubawardDownload(
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new UsaSpendingDownload { FileName = File2025, FileUrl = FileAddress });
        client
            .GetDownloadStatus(File2025, Arg.Any<CancellationToken>())
            .Returns(Status(UsaSpendingDownload.Finished));
        client
            .DownloadFile(FileAddress, Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Stream>().WriteAsync(archive).AsTask());
        return client;
    }

    private static byte[] HeaderOnlyArchive(string lostColumn)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var source = ZipFile.OpenRead(Fixture);
            using var reader = new StreamReader(source.Entries.Single().Open());
            var header = reader.ReadLine();
            if (lostColumn != null)
                header = header.Replace(lostColumn, "renamed_column");
            using var entry = new StreamWriter(
                zip.CreateEntry("All_Contracts_Subawards_broken_1.csv").Open()
            );
            entry.Write(header + "\r\n");
        }
        return stream.ToArray();
    }

    private static string Fixture =>
        Path.Combine(
            AppContext.BaseDirectory,
            "GovernmentContracts",
            "Fixtures",
            "usaspending-subawards-treasury-2024-10-15.zip"
        );

    private static GovernmentSubcontractsImportService Service(
        DbContextOptions<EquiblesFinancialDbContext> options,
        IUsaSpendingClient client,
        TimeProvider clock,
        ISecEdgarClient sec = null,
        Func<IServiceScopeFactory, SubsidiaryListCapture> capture = null
    )
    {
        var scopes = ScopeFactory(options);
        return new GovernmentSubcontractsImportService(
            scopes,
            client,
            new RecipientResolver(scopes),
            new ErrorReporter(scopes, NullLogger<ErrorReporter>.Instance),
            clock,
            NullLogger<GovernmentSubcontractsImportService>.Instance,
            capture?.Invoke(scopes) ?? (sec == null ? null : new SubsidiaryListCapture(scopes, sec))
        )
        {
            ProfilePause = TimeSpan.Zero,
        };
    }

    private static (Guid Ibm, Guid BoozAllen, Guid Kforce) SeedCompanies(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        using var seed = NewContext(options);
        var ibm = Company("IBM", "International Business Machines Corp", "NY");
        var boozAllen = Company("BAH", "Booz Allen Hamilton Holding Corp", "VA");
        var kforce = Company("KFRC", "Kforce Inc", "FL");
        seed.AddRange(ibm, boozAllen, kforce);
        seed.SaveChanges();
        return (ibm.Id, boozAllen.Id, kforce.Id);
    }

    private static Equibles.CommonStocks.Data.Models.EquityIssuer Company(
        string ticker,
        string name,
        string state
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: ticker
        );
        issuer.BusinessStateOrCountry = state;
        return issuer;
    }

    private static DbContextOptions<EquiblesFinancialDbContext> NewDbOptions() =>
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), Databases)
            .Options;

    private static EquiblesFinancialDbContext NewContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    ) =>
        new(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new GovernmentContractsModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
                new Equibles.UnitTests.Sec.DocumentOnlyModuleConfiguration(),
            }
        );

    private static IServiceScopeFactory ScopeFactory(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext(options));
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<GovernmentSubcontractRepository>();
        services.AddScoped<GovernmentSubcontractPartyRepository>();
        services.AddScoped<GovernmentSubcontractScanRepository>();
        services.AddScoped<GovernmentSubcontractOwnerListRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<SecFilingArtifactRepository>();
        services.AddScoped<ISecDocumentHtmlNormalizer, SecDocumentHtmlNormalizer>();
        services.AddScoped<
            ISecDocumentHtmlToMarkdownConverter,
            SecDocumentHtmlToMarkdownConverter
        >();
        services.AddScoped<ErrorRepository>();
        services.AddScoped<ErrorManager>();
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
