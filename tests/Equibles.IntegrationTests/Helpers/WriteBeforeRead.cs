using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Runs a write of another session before a read that <paramref name="reads"/> picks is sent, up to
/// <paramref name="times"/> times, so a test can put a commit between two statements of one search.
/// </summary>
public sealed class WriteBeforeRead(Func<string, bool> reads, Func<Task> write, int times = 1)
    : DbCommandInterceptor
{
    public int Writes { get; private set; }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        if (Writes < times && reads(command.CommandText))
        {
            Writes++;
            await write();
        }
        return result;
    }
}
