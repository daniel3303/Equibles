using Newtonsoft.Json;

namespace Equibles.Integrations.Sec.Models.Responses;

internal class CompanyTickersResponse
{
    [JsonProperty("fields")]
    public List<string> Fields { get; set; } = [];

    // Null when the file has no such property, which is a changed layout and not an empty directory.
    [JsonProperty("data")]
    public List<List<object>> Data { get; set; }
}
