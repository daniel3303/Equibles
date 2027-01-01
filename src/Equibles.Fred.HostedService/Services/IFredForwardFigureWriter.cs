using Equibles.Fred.HostedService.Models;

namespace Equibles.Fred.HostedService.Services;

public interface IFredForwardFigureWriter
{
    /// <summary>Appends a published figure. An identical evidence identity is accepted once.</summary>
    Task Write(ForwardFigureInput input, CancellationToken cancellationToken = default);
}
