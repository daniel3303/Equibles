using Equibles.Fred.HostedService.Models;

namespace Equibles.Fred.HostedService.Services;

public interface IFredForwardFigureWriter
{
    /// <summary>Appends a published figure. Repeated writes of the same reading for the same announcement are accepted once.</summary>
    Task Write(ForwardFigureInput input, CancellationToken cancellationToken = default);
}
