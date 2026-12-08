using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.Data;

/// <summary>
/// A module whose rules run inside every save of a context it configures, whichever host or test builds the context.
/// Each interceptor is shared by every context, so it must hold no state of its own.
/// </summary>
public interface IInterceptingModule
{
    IEnumerable<IInterceptor> Interceptors { get; }
}
