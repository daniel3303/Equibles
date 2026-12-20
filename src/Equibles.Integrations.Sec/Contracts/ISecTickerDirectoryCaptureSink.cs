using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>
/// Offered every read of SEC's ticker and exchange file once it has ended, after the client's own
/// retries. An implementation never throws: the read's caller needs the directory whether or not
/// its capture was kept. Integrations.Sec stores nothing, so the default keeps nothing
/// (<see cref="NullSecTickerDirectoryCaptureSink"/>) and the worker supplies a storing one.
/// </summary>
public interface ISecTickerDirectoryCaptureSink
{
    Task Captured(SecTickerDirectoryCapture capture);
}
