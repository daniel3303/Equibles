namespace Equibles.Integrations.EquiblesApi.Models;

// A started sign-in: the code the user approves at VerificationUri, and the DeviceCode the install polls with.
public class DeviceCodeGrant
{
    public string DeviceCode { get; set; }
    public string UserCode { get; set; }
    public string VerificationUri { get; set; }
    public string VerificationUriComplete { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int IntervalSeconds { get; set; }
}
