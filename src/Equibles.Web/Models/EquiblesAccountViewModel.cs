using Equibles.EquiblesApi.Data.Models;

namespace Equibles.Web.Models;

public class EquiblesAccountViewModel
{
    // EquiblesApi:Enabled: the worker syncs prices from the account instead of Yahoo.
    public bool Enabled { get; set; }

    // An API key in the environment signs every call, so the Connect button is not offered.
    public bool ApiKeyConfigured { get; set; }

    public string AccountBaseUrl { get; set; }
    public EquiblesAccountConnection Connection { get; set; }

    public bool Connected => Connection?.IsConnected == true;
    public bool SignInPending => Connection?.PendingDeviceCode != null && !Connected;
}
