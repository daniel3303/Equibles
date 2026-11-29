using System.Net;
using Equibles.Integrations.GovernmentContracts;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.GovernmentContracts;

public class UsaSpendingClientSubawardDownloadTests
{
    // The id USAspending serves this entity's profile under, checked against the live API.
    private const string Uei = "HRKASNMJX7L1";
    private const string Recipient = "e855c70b-1599-5f1e-e468-285717debeb2";

    [Fact]
    public async Task GetRecipientProfileByUei_reads_the_parent_level_when_the_entity_has_no_child_level()
    {
        var handler = new Answers(request =>
            request.EndsWith($"{Recipient}-P/")
                ? (
                    HttpStatusCode.OK,
                    $$"""{"recipient_id":"{{Recipient}}-P","name":"ACME CORP","uei":"{{Uei}}"}"""
                )
                : Missing(request)
        );

        var profile = await NewClient(handler).GetRecipientProfileByUei(" hrkasnmjx7l1 ");

        profile.RecipientId.Should().Be($"{Recipient}-P");
        handler
            .Requests.Should()
            .HaveCount(2)
            .And.OnlyContain(request => request.Contains(Recipient));
    }

    [Fact]
    public async Task GetRecipientProfileByUei_is_null_when_USAspending_holds_no_recipient_at_any_level()
    {
        var handler = new Answers(Missing);

        var profile = await NewClient(handler).GetRecipientProfileByUei(Uei);

        profile.Should().BeNull();
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetRecipientProfileByUei_refuses_a_profile_that_names_another_entity()
    {
        var handler = new Answers(_ =>
            (
                HttpStatusCode.OK,
                """{"recipient_id":"x-C","name":"SOMEONE ELSE","uei":"ZZZZZZZZZZZ9"}"""
            )
        );

        (await NewClient(handler).GetRecipientProfileByUei(Uei)).Should().BeNull();
    }

    [Fact]
    public async Task RequestSubawardDownload_asks_for_contract_subawards_by_their_own_action_date()
    {
        var handler = new Answers(_ =>
            (
                HttpStatusCode.OK,
                """{"status_url":"https://api.usaspending.gov/api/v2/download/status?file_name=All_Contracts_Subawards_1.zip","file_name":"All_Contracts_Subawards_1.zip","file_url":"https://files.usaspending.gov/generated_downloads/All_Contracts_Subawards_1.zip"}"""
            )
        );

        var download = await NewClient(handler)
            .RequestSubawardDownload(new DateOnly(2024, 10, 1), new DateOnly(2025, 9, 30));

        download.FileName.Should().Be("All_Contracts_Subawards_1.zip");
        download
            .FileUrl.Should()
            .Be("https://files.usaspending.gov/generated_downloads/All_Contracts_Subawards_1.zip");
        handler.Requests.Should().Equal("https://api.usaspending.gov/api/v2/bulk_download/awards/");
        var filters = JObject.Parse(handler.Bodies.Single())["filters"];
        filters["sub_award_types"].Values<string>().Should().Equal("procurement");
        filters["prime_award_types"]
            .Should()
            .BeNull("an empty list is refused, and prime awards are not wanted");
        filters["date_type"].Value<string>().Should().Be("action_date");
        filters["date_range"]["start_date"].Value<string>().Should().Be("2024-10-01");
        filters["date_range"]["end_date"].Value<string>().Should().Be("2025-09-30");
        filters["agencies"].Single()["name"].Value<string>().Should().Be("All");
    }

    [Fact]
    public async Task GetDownloadStatus_reads_how_far_the_file_is()
    {
        var handler = new Answers(_ =>
            (
                HttpStatusCode.OK,
                """{"file_name":"a b.zip","status":"running","total_rows":null,"message":null,"file_url":"https://files.usaspending.gov/generated_downloads/a b.zip"}"""
            )
        );

        var status = await NewClient(handler).GetDownloadStatus("a b.zip");

        status.Status.Should().Be("running");
        handler
            .Requests.Should()
            .Equal("https://api.usaspending.gov/api/v2/download/status?file_name=a%20b.zip");
    }

    private static (HttpStatusCode, string) Missing(string request)
    {
        var id = request.TrimEnd('/').Split('/').Last();
        return (HttpStatusCode.BadRequest, $$"""{"detail":"Recipient ID not found: '{{id}}'."}""");
    }

    private static UsaSpendingClient NewClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), Substitute.For<ILogger<UsaSpendingClient>>());

    private sealed class Answers(Func<string, (HttpStatusCode Status, string Body)> answer)
        : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request.RequestUri.AbsoluteUri);
            if (request.Content != null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body) = answer(request.RequestUri.AbsoluteUri);
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
