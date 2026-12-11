using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.HostedService.Models;

// RequiredFilerCik carries a departed filer pass's rule into the retry: the submission must name
// that CIK as a filer, or nothing is stored.
public record DeferredFiling(
    EquityIssuer Company,
    FilingData Filing,
    DocumentType DocumentType,
    string RequiredFilerCik = null
);
