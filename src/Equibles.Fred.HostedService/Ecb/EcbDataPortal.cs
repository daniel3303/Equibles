using System.Net.Http;

namespace Equibles.Fred.HostedService.Ecb;

// Shared HTTP transport and URL builders for the ECB Data Portal's SDMX 2.1 REST service.
public static class EcbDataPortal
{
    public const string ClientName = "EcbDataPortal";

    private const string DataAddress = "https://data-api.ecb.europa.eu/service/data/";
    private const string DatasetPageAddress = "https://data.ecb.europa.eu/data/datasets/";

    public static void ConfigureClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromMinutes(2);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
    }

    public static Uri DataUrl(string dataflow, string key, string query)
    {
        var prefix = dataflow + ".";
        var relativeKey = key.StartsWith(prefix, StringComparison.Ordinal)
            ? key[prefix.Length..]
            : key;
        return new Uri($"{DataAddress}{dataflow}/{relativeKey}?{query}");
    }

    public static string DatasetUrl(string dataflow, string fullSourceKey) =>
        $"{DatasetPageAddress}{dataflow}/{fullSourceKey}";

    public static async Task<string> Get(
        HttpClient client,
        Uri address,
        CancellationToken cancellationToken
    )
    {
        using var response = await client.GetAsync(address, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
