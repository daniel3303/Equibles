using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Net.Sockets;
using Equibles.Core.AutoWiring;
using Equibles.Data.Extensions;
using Equibles.Messaging.Extensions;
using Equibles.Search.Extensions;
using Equibles.Sec.FinancialFacts.Repositories.Extensions;
using Equibles.Web.Authentication;
using Equibles.Web.DatabaseMigrations;
using Equibles.Web.Extensions;
using Equibles.Web.FlashMessage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.Extensions.Options;
using Npgsql;
using Serilog;
using Serilog.Events;

namespace Equibles.Web;

public partial class Program
{
    public const string MigrateArgument = "--migrate";

    public static async Task<int> Main(string[] args)
    {
        var migrateOnly = args.Contains(MigrateArgument);
        var builder = WebApplication.CreateBuilder(
            args.Where(arg => arg != MigrateArgument).ToArray()
        );
        // The hosts log warnings and worse by default, which would hide a long migration's progress.
        if (migrateOnly && string.IsNullOrEmpty(builder.Configuration["MinimumLogLevel"]))
            builder.Configuration["MinimumLogLevel"] = nameof(LogEventLevel.Information);
        ConfigureServices(builder);
        var app = builder.Build();
        if (migrateOnly)
            return await MigrateAndExit(app);

        if (MigrationOptions(app).ApplyOnStartup)
            await ApplyMigrationsAsync(app);
        else if (!await DatabaseIsCurrent(app))
            return 1;
        ConfigurePipeline(app);
        await app.RunAsync();
        return 0;
    }

    public static void ConfigureServices(WebApplicationBuilder builder)
    {
        builder.Services.AddSerilog(config =>
        {
            config.ReadFrom.Configuration(builder.Configuration);
            var minLevel = builder.Configuration["MinimumLogLevel"];
            if (
                !string.IsNullOrEmpty(minLevel)
                && Enum.TryParse<LogEventLevel>(minLevel, true, out var level)
            )
            {
                config.MinimumLevel.Is(level);
            }
        });

        Equibles.Plugins.PluginLoader.LoadAll();

        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
        builder.Services.AddEquiblesFinancialDbContext(
            connectionString,
            modules => modules.AddAllModules(),
            migrationsAssembly: typeof(Equibles.Migrations.DesignTimeDbContextFactory).Assembly
        );
        builder.Services.Configure<DatabaseMigrationOptions>(
            builder.Configuration.GetSection(DatabaseMigrationOptions.SectionName)
        );
        builder.Services.AddAllRepositories();
        builder.Services.AddFinancialConceptCatalog();
        // Discovers every ISearchProvider in loaded Equibles.* assemblies (mirrors
        // AddAllRepositories) so new modules join global search with no host change.
        builder.Services.AddEquiblesSearch();

        // MassTransit (Postgres SQL transport, no outbox in OSS — direct publish).
        // Web subscribes to events published by other hosts — e.g. the live
        // ScraperActivity feed from the worker. The consumer scan is restricted
        // to Equibles.Web's own assembly: worker-only consumers (e.g. the
        // Holdings rescan signal handler) require services the web host never
        // registers, so picking them up here would crash service-provider
        // validation as soon as a referenced HostedService assembly loads.
        builder.Services.AddMessaging(
            builder.Configuration,
            consumerAssemblies: [typeof(Program).Assembly]
        );

        builder.Services.AutoWireServicesFrom<Equibles.Errors.BusinessLogic.ErrorManager>();
        builder.Services.AutoWireServicesFrom<Equibles.Web.Services.StockTabService>();
        // Media file access: readers (DocumentProcessor, the document viewer) resolve
        // IFileManager to load blob content regardless of storage backend.
        builder.Services.AutoWireServicesFrom<Equibles.Media.BusinessLogic.FileManager>();
        // Holdings business-logic services the portal consumes directly (e.g. the smart-money
        // index manager). Repositories these depend on are registered by AddAllRepositories.
        builder.Services.AutoWireServicesFrom<Equibles.Holdings.BusinessLogic.SmartMoneyIndexManager>();
        // The SEC Filings search provider (discovered by AddEquiblesSearch) depends on the hybrid
        // BM25 + semantic searcher and the embedding client, both [Service]s in Sec.BusinessLogic.
        // Register that assembly + bind EmbeddingConfig so the query can embed at request time —
        // mirrors the MCP host; without it SecDocumentSearchProvider can't resolve HybridChunkSearcher
        // and service-provider validation fails at startup.
        builder.Services.AutoWireServicesFrom<Equibles.Sec.BusinessLogic.Search.RagManager>();
        // A search inside one filing ranks that filing's own passages instead of asking the index.
        builder.Services.AddSingleton(Equibles.Sec.BusinessLogic.Search.PassageWordCounts.Shipped);
        builder.Services.Configure<Equibles.Sec.BusinessLogic.Embeddings.EmbeddingConfig>(
            builder.Configuration.GetSection("Embedding")
        );
        builder.Services.Configure<Equibles.Sec.Repositories.RepeatedReportOptions>(
            builder.Configuration.GetSection("RepeatedReports")
        );
        builder.Services.Configure<Equibles.Media.BusinessLogic.Configuration.FileStorageOptions>(
            builder.Configuration.GetSection("FileStorage")
        );

        var authSettings =
            builder.Configuration.GetSection("Auth").Get<AuthSettings>() ?? new AuthSettings();
        builder.Services.Configure<AuthSettings>(builder.Configuration.GetSection("Auth"));

        // Worker:MinSyncDate marks the scrapers' backfill floor; historical views
        // clamp their series to it so partial pre-floor data never renders.
        builder.Services.Configure<Equibles.Core.Configuration.WorkerOptions>(
            builder.Configuration.GetSection("Worker")
        );

        // The Equibles account page signs the install in; the worker then syncs prices with it.
        builder.Services.Configure<Equibles.Integrations.EquiblesApi.Configuration.EquiblesApiOptions>(
            builder.Configuration.GetSection(
                Equibles.Integrations.EquiblesApi.Configuration.EquiblesApiOptions.SectionName
            )
        );
        Equibles.EquiblesApi.BusinessLogic.Extensions.ServiceCollectionExtensions.AddEquiblesApiAccount(
            builder.Services
        );

        builder
            .Services.AddAuthentication(EnvAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, EnvAuthHandler>(
                EnvAuthHandler.SchemeName,
                null
            );

        if (authSettings.IsEnabled)
        {
            builder.Services.AddAuthorization(options =>
            {
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
            });
        }
        else
        {
            builder.Services.AddAuthorization();
        }

        builder.Services.Configure<RouteOptions>(options =>
        {
            options.LowercaseUrls = true;
        });

        builder.Services.AddHttpClient();

        // Both public hosts read proven revenue totals everywhere revenue is shown.
        builder.Services.AddSingleton<Equibles.Sec.FinancialFacts.Repositories.RevenueTotalsOptIn>();
        builder.Services.AddScoped<Equibles.Web.Filters.StatusBadgeFilter>();
        builder.Services.AddScoped<Equibles.Web.Filters.VersionCheckFilter>();
        builder
            .Services.AddControllersWithViews(options =>
            {
                options.Filters.AddService<Equibles.Web.Filters.StatusBadgeFilter>();
                options.Filters.AddService<Equibles.Web.Filters.VersionCheckFilter>();
            })
            .AddRazorRuntimeCompilation();

        var keysDirectory = builder.Configuration["DataProtection:KeysDirectory"] ?? "/app/keys";
        builder
            .Services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSession();
        builder.Services.AddFlashMessage();
        builder.Services.AddHealthChecks();

        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
        {
            options.Level = CompressionLevel.Fastest;
        });
        builder.Services.Configure<GzipCompressionProviderOptions>(options =>
        {
            options.Level = CompressionLevel.Fastest;
        });
    }

    /// <summary>Migrates the database at the start of a host that then serves it.</summary>
    public static Task ApplyMigrationsAsync(WebApplication app) =>
        new DatabaseMigrator(app.Services, app.Logger).Migrate(
            MigrationOptions(app).ResolveCommandTimeoutSeconds(migrateOnly: false)
        );

    // The Compose file's migrate service. The exit code is all its dependents see: zero starts
    // them, anything else fails the deployment and leaves them stopped.
    private static async Task<int> MigrateAndExit(WebApplication app)
    {
        await using (app)
        {
            try
            {
                await new DatabaseMigrator(app.Services, app.Logger).Migrate(
                    MigrationOptions(app).ResolveCommandTimeoutSeconds(migrateOnly: true)
                );
                app.Logger.LogInformation("The database is up to date.");
                return 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogCritical(ex, "The database was not migrated: {Reason}", ex.Message);
                return 1;
            }
        }
    }

    // For a host whose migrations another process applies: serving a schema that is behind this
    // build would fail on every read of a new column.
    private static async Task<bool> DatabaseIsCurrent(WebApplication app)
    {
        var pending = await new DatabaseMigrator(app.Services, app.Logger).FindPending();
        if (pending.Count == 0)
            return true;
        app.Logger.LogCritical(
            "The database is {Count} migration(s) behind this build, and this host is set not to apply "
                + "them (DatabaseMigrations__ApplyOnStartup=false). Run "
                + "`docker compose up -d --build`, which runs the migrate service before the web service. "
                + "Pending: {Migrations}.",
            pending.Count,
            string.Join(", ", pending)
        );
        return false;
    }

    private static DatabaseMigrationOptions MigrationOptions(WebApplication app) =>
        app.Services.GetRequiredService<IOptions<DatabaseMigrationOptions>>().Value;

    // pg_search ships no downgrade scripts, so a database whose extension is newer than the
    // image's fails ALTER EXTENSION ... UPDATE with an error that names no remedy.
    public static async Task<string> FindSearchExtensionAheadOfImage(DbConnection connection)
    {
        var opened = connection.State != ConnectionState.Open;
        try
        {
            if (opened)
                await connection.OpenAsync();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // No database yet: the migration creates it, and nothing is installed to check.
            return null;
        }
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT e.extversion, a.default_version, current_setting('server_version_num')::int / 10000
                FROM pg_extension e
                JOIN pg_available_extensions a ON a.name = e.extname
                WHERE e.extname = 'pg_search'
                """;
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return null;
            return DescribeSearchExtensionAheadOfImage(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetInt32(2)
            );
        }
        finally
        {
            if (opened)
                await connection.CloseAsync();
        }
    }

    public static string DescribeSearchExtensionAheadOfImage(
        string installed,
        string imageDefault,
        int postgresMajor
    )
    {
        if (
            !Version.TryParse(installed, out var installedVersion)
            || !Version.TryParse(imageDefault, out var imageVersion)
            || installedVersion <= imageVersion
        )
            return null;
        return $"This database uses pg_search {installed}, newer than the {imageDefault} in the "
            + "ParadeDB image now running, and pg_search cannot be downgraded. Set "
            + $"PARADEDB_IMAGE=paradedb/paradedb:{installed}-pg{postgresMajor} in .env and run "
            + "`docker compose up -d` again (see Updating in the README).";
    }

    public static async Task RetryOnTransientConnectionFailure(
        Func<Task> operation,
        Microsoft.Extensions.Logging.ILogger logger,
        int maxAttempts,
        TimeSpan delay
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientConnectionFailure(ex))
            {
                logger.LogWarning(
                    ex,
                    "Database not reachable yet (attempt {Attempt}/{MaxAttempts}); retrying in {Delay}s.",
                    attempt,
                    maxAttempts,
                    delay.TotalSeconds
                );
                await Task.Delay(delay);
            }
        }
    }

    public static bool IsTransientConnectionFailure(Exception ex) =>
        ex switch
        {
            // TCP refused / unreachable while ParadeDB is restarting.
            NpgsqlException { InnerException: SocketException } => true,
            // "cannot_connect_now" — server is in startup.
            PostgresException { SqlState: "57P03" } => true,
            _ => false,
        };

    public static void ConfigurePipeline(WebApplication app)
    {
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Home/Error");
            app.UseHsts();
        }

        // Re-execute to the branded Error page for status-code responses that
        // carry no body — most importantly a 404 from an unmatched route, which
        // otherwise reaches the user as an empty browser error page. Registered in
        // every environment: UseExceptionHandler above only covers thrown
        // exceptions, not bare status codes. HomeController.Error reads the {0}
        // status code from the route and renders the matching message.
        app.UseStatusCodePagesWithReExecute("/home/error/{0}");

        app.UseSecurityHeaders();
        app.UseResponseCompression();

        app.UseStaticFiles(
            new StaticFileOptions
            {
                OnPrepareResponse = ctx =>
                {
                    var headers = ctx.Context.Response.Headers;

                    if (ctx.Context.Request.Path.StartsWithSegments("/dist"))
                    {
                        // Vite-built assets use asp-append-version (content hash query string),
                        // so they can be cached indefinitely — a new hash busts the cache on deploy.
                        headers.CacheControl = "public, max-age=31536000, immutable";
                    }
                    else
                    {
                        headers.CacheControl = "public, max-age=86400";
                    }
                },
            }
        );
        app.UseRewriter(BuildLegacyUrlRedirects());
        app.UseRouting();
        app.UseSession();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHealthChecks("/healthz").AllowAnonymous();
        app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
    }

    // 301 redirects from the old stock/holdings/institution URLs to the new
    // lowercase kebab-case slugs. Patterns are case-insensitive ((?i)) so both
    // the old PascalCase and old no-separator variants redirect; the rewriter
    // preserves the query string and prepends the leading slash automatically.
    private static RewriteOptions BuildLegacyUrlRedirects()
    {
        const int movedPermanently = StatusCodes.Status301MovedPermanently;
        return new RewriteOptions()
            // Stock detail tabs (ticker captured in $1)
            .AddRedirect(
                "(?i)^stocks/([^/]+)/shortvolume/?$",
                "stocks/$1/short-volume",
                movedPermanently
            )
            .AddRedirect(
                "(?i)^stocks/([^/]+)/shortinterest/?$",
                "stocks/$1/short-interest",
                movedPermanently
            )
            .AddRedirect(
                "(?i)^stocks/([^/]+)/insidertrading/?$",
                "stocks/$1/insider-trading",
                movedPermanently
            )
            .AddRedirect(
                "(?i)^stocks/([^/]+)/congressionaltrades/?$",
                "stocks/$1/congressional-trades",
                movedPermanently
            )
            // 13F / Holdings activity
            .AddRedirect("(?i)^holdings/stats/?$", "holdings/13f-statistics", movedPermanently)
            .AddRedirect(
                "(?i)^holdings/filings/?$",
                "holdings/latest-13f-filings",
                movedPermanently
            )
            .AddRedirect("(?i)^holdings/trends/?$", "holdings/13f-trends", movedPermanently)
            .AddRedirect(
                "(?i)^holdings/double-down/?$",
                "holdings/double-down-report",
                movedPermanently
            )
            .AddRedirect(
                "(?i)^holdings/heatmap/?$",
                "holdings/conviction-heat-map",
                movedPermanently
            )
            .AddRedirect("(?i)^holdings/mostheld/?$", "holdings/most-held", movedPermanently)
            // Institution profiles
            .AddRedirect(
                "(?i)^institutions/overlap/?$",
                "institutions/overlap-matrix",
                movedPermanently
            );
    }
}
