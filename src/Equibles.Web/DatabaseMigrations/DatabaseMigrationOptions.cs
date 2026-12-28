namespace Equibles.Web.DatabaseMigrations;

/// <summary>Bound from the <c>DatabaseMigrations</c> section.</summary>
public class DatabaseMigrationOptions
{
    public const string SectionName = "DatabaseMigrations";

    /// <summary>
    /// Whether the web host migrates the database before it serves. The Compose file turns it off,
    /// because its <c>migrate</c> service does that work; the host then only refuses to serve a
    /// database that is behind.
    /// </summary>
    public bool ApplyOnStartup { get; set; } = true;

    /// <summary>
    /// How long one migration statement may run, zero for no limit. Unset, a migrate-only run has
    /// no limit and a migrating web host allows an hour.
    /// </summary>
    public int? CommandTimeoutSeconds { get; set; }

    public int ResolveCommandTimeoutSeconds(bool migrateOnly) =>
        CommandTimeoutSeconds ?? (migrateOnly ? 0 : (int)TimeSpan.FromHours(1).TotalSeconds);
}
