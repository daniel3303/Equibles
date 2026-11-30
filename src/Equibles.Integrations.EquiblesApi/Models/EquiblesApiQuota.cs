namespace Equibles.Integrations.EquiblesApi.Models;

// The daily counter as the API's rate-limit headers last reported it.
public record EquiblesApiQuota(int Limit, int Remaining, DateTime ResetsAt);
