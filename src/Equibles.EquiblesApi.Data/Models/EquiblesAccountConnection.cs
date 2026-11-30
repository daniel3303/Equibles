using System.ComponentModel.DataAnnotations;

namespace Equibles.EquiblesApi.Data.Models;

// The Equibles account this install signed in to with a device code; the install keeps one row at most.
public class EquiblesAccountConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // A started sign-in waiting for the user to approve its code; cleared once it completes, is denied or expires.
    [MaxLength(512)]
    public string PendingDeviceCode { get; set; }

    [MaxLength(64)]
    public string PendingUserCode { get; set; }

    [MaxLength(512)]
    public string PendingVerificationUri { get; set; }

    public DateTime? PendingExpiresAt { get; set; }
    public int PendingIntervalSeconds { get; set; }

    // Stored as issued, like the API key the install's environment holds: the tokens only read data, and the
    // account revokes them from its Connected Apps page. The web and worker share no key ring to encrypt them with.
    public string AccessToken { get; set; }
    public DateTime? AccessTokenExpiresAt { get; set; }
    public string RefreshToken { get; set; }

    public DateTime? ConnectedAt { get; set; }

    // Why the install stopped using the connection (the account revoked it), shown on the Status page.
    [MaxLength(512)]
    public string LastError { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public bool IsConnected => !string.IsNullOrEmpty(RefreshToken);
}
