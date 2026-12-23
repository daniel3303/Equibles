using Microsoft.Playwright;

namespace Equibles.Congress.HostedService.Services;

/// <summary>
/// Opens the browser context a Senate eFD session runs in. The default opens one
/// direct context; a host that sends outbound traffic through proxies registers its
/// own to choose the connection, and may load the home page on several until the
/// site lets one in.
/// </summary>
public interface ISenateBrowserContextOpener
{
    /// <summary>
    /// Opens a context, runs <paramref name="loadHome"/> in it—including accepting the
    /// prohibition agreement, which throws an observed <see cref="SenateAccessDeniedException"/>
    /// when refused so a routing opener can try another connection—and returns it with the
    /// home page's answer. A context the opener does not return is closed before this returns.
    /// </summary>
    Task<SenateBrowserContext> Open(
        IBrowser browser,
        string homeUrl,
        Func<IBrowserContext, Task<IResponse>> loadHome
    );
}
