using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Equibles.Web.DatabaseMigrations;

/// <summary>
/// Logs each migration as it starts and ends. Entity Framework announces only the start, so a
/// migration has ended when the next one starts or when the whole run returns.
/// </summary>
internal sealed class MigrationProgress(Microsoft.Extensions.Logging.ILogger logger)
{
    private readonly Stopwatch _elapsed = new();
    private string _current;
    private int _started;
    private int _total;

    public void Attach(DbContextOptionsBuilder options) =>
        options.LogTo((id, _) => id == RelationalEventId.MigrationApplying, Started);

    public void Expect(int total) => _total = total;

    public void Finished()
    {
        if (_current == null)
            return;
        logger.LogInformation(
            "Applied migration {Migration} in {Elapsed}.",
            _current,
            _elapsed.Elapsed
        );
        _current = null;
    }

    public void Failed()
    {
        if (_current == null)
            return;
        logger.LogError(
            "Migration {Migration} failed after {Elapsed}.",
            _current,
            _elapsed.Elapsed
        );
        _current = null;
    }

    private void Started(EventData data)
    {
        Finished();
        _current = ((MigrationEventData)data)
            .Migration.GetType()
            .GetCustomAttribute<MigrationAttribute>()
            .Id;
        _started++;
        _elapsed.Restart();
        logger.LogInformation(
            "Applying migration {Number} of {Total}: {Migration}.",
            _started,
            _total,
            _current
        );
    }
}
