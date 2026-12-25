using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// SEC's full-text search over invented filings. It is hand-made in the shape SEC answers in; no
/// recorded answer backs it yet.
/// </summary>
internal sealed class SyntheticSecSearch : HttpMessageHandler
{
    private readonly Dictionary<string, List<JsonObject>> _hits = new(StringComparer.Ordinal);

    public List<Uri> Requests { get; } = [];

    /// <summary>Changes an answer before it is sent; the second argument is the page's offset.</summary>
    public Action<JsonObject, int> Alter { get; set; } = (_, _) => { };

    public Func<HttpResponseMessage> Instead { get; set; }

    public void File(
        string cusip,
        string accession,
        DateOnly filedOn,
        string form,
        params string[] ciks
    )
    {
        if (!_hits.TryGetValue(cusip, out var hits))
            _hits[cusip] = hits = [];
        hits.Add(
            new JsonObject
            {
                ["_index"] = "edgar_file",
                ["_id"] = $"{accession}:document{hits.Count}.htm",
                ["_score"] = 10.5,
                ["_source"] = new JsonObject
                {
                    ["ciks"] = new JsonArray([
                        .. ciks.Select(cik => (JsonNode)cik.PadLeft(10, '0')),
                    ]),
                    ["display_names"] = new JsonArray([
                        .. ciks.Select(cik => (JsonNode)$"Company {cik}"),
                    ]),
                    ["root_forms"] = new JsonArray(form.Replace("/A", "")),
                    ["form"] = form,
                    ["file_date"] = Day(filedOn),
                    ["adsh"] = accession,
                },
            }
        );
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        Requests.Add(request.RequestUri);
        if (Instead != null)
            return Task.FromResult(Instead());
        var asked = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var phrase = asked["q"]!.Trim('"');
        var offset = int.Parse(asked["from"] ?? "0", CultureInfo.InvariantCulture);
        var hits = _hits.GetValueOrDefault(phrase) ?? [];
        var answer = new JsonObject
        {
            ["took"] = 12,
            ["timed_out"] = false,
            ["_shards"] = new JsonObject
            {
                ["total"] = 50,
                ["successful"] = 50,
                ["skipped"] = 0,
                ["failed"] = 0,
            },
            ["hits"] = new JsonObject
            {
                ["total"] = new JsonObject { ["value"] = hits.Count, ["relation"] = "eq" },
                ["max_score"] = 10.5,
                ["hits"] = new JsonArray([
                    .. hits.Skip(offset).Take(100).Select(hit => hit.DeepClone()),
                ]),
            },
            ["query"] = new JsonObject
            {
                ["query"] = new JsonObject
                {
                    ["bool"] = new JsonObject
                    {
                        ["must"] = new JsonArray(
                            new JsonObject
                            {
                                ["match_phrase"] = new JsonObject { ["doc_text"] = phrase },
                            }
                        ),
                        ["must_not"] = new JsonArray(),
                        ["should"] = new JsonArray(),
                        ["filter"] = new JsonArray(
                            new JsonObject
                            {
                                ["terms"] = new JsonObject
                                {
                                    ["root_forms"] = new JsonArray([
                                        .. asked["forms"]!
                                            .Split(',')
                                            .Select(form => (JsonNode)form),
                                    ]),
                                },
                            },
                            new JsonObject
                            {
                                ["range"] = new JsonObject
                                {
                                    ["file_date"] = new JsonObject
                                    {
                                        ["gte"] = asked["startdt"],
                                        ["lte"] = asked["enddt"],
                                    },
                                },
                            }
                        ),
                    },
                },
                ["from"] = offset,
                ["size"] = 100,
            },
        };
        Alter(answer, offset);
        return Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    answer.ToJsonString(),
                    Encoding.UTF8,
                    "application/json"
                ),
            }
        );
    }

    private static string Day(DateOnly day) =>
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
