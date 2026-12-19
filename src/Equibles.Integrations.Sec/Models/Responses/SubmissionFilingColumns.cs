using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Integrations.Sec.Models.Responses;

internal sealed class SubmissionFilingColumns : RecentFilings
{
    // An absent accession column in a historical file is a failed read.
    public SubmissionFilingColumns() => AccessionNumber = null;

    // Historical files normally have only filing columns. A supplied CIK still has to match.
    [JsonProperty("cik")]
    public JToken Cik { get; set; }

    [JsonProperty("size")]
    public List<long?> Size { get; set; } = [];
}
