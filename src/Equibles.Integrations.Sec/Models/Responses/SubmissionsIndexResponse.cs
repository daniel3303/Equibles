using Newtonsoft.Json;

namespace Equibles.Integrations.Sec.Models.Responses;

internal sealed class SubmissionsIndexResponse
{
    [JsonProperty("cik")]
    public string Cik { get; set; }

    [JsonProperty("filings")]
    public SubmissionsFilingsDirectory Filings { get; set; }
}
