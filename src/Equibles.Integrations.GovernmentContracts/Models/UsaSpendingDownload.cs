using Newtonsoft.Json;

namespace Equibles.Integrations.GovernmentContracts.Models;

/// <summary>
/// A bulk download USAspending generates on request: the answer to the request names the file,
/// and the status endpoint reports on it until the file is ready at <see cref="FileUrl"/>.
/// </summary>
public class UsaSpendingDownload
{
    public const string Finished = "finished";
    public const string Failed = "failed";

    [JsonProperty("file_name")]
    public string FileName { get; set; }

    [JsonProperty("file_url")]
    public string FileUrl { get; set; }

    /// <summary>"ready" (queued), "running", "finished" or "failed"; absent on the answer to the request itself.</summary>
    [JsonProperty("status")]
    public string Status { get; set; }

    [JsonProperty("total_rows")]
    public long? TotalRows { get; set; }

    [JsonProperty("message")]
    public string Message { get; set; }
}
