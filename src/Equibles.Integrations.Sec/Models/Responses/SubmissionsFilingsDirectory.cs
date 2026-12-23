using Newtonsoft.Json;

namespace Equibles.Integrations.Sec.Models.Responses;

internal sealed class SubmissionsFilingsDirectory
{
    [JsonProperty("recent")]
    public SubmissionFilingColumns Recent { get; set; }

    [JsonProperty("files")]
    public List<SubmissionsArchiveEntry> Files { get; set; } = [];
}
