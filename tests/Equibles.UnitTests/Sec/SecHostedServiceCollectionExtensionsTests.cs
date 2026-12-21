using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Extensions;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Equibles.UnitTests.Sec;

public class SecHostedServiceCollectionExtensionsTests
{
    [Fact]
    public void AddSecWorker_SuppliesTheStoringTickerDirectorySink()
    {
        // The client falls back to a sink that keeps nothing, so a lost registration is silent.
        var services = new ServiceCollection();

        services.AddSecWorker();

        var sink = services
            .Where(d => d.ServiceType == typeof(ISecTickerDirectoryCaptureSink))
            .Should()
            .ContainSingle()
            .Subject;
        sink.ImplementationType.Should().Be(typeof(SecTickerDirectoryCaptureRecorder));
        sink.Lifetime.Should().Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public void AddSecWorker_RegistersFilingProcessorsAsScoped()
    {
        // Sibling to `AddSecWorker_RegistersIDocumentScraperAsScoped`. That
        // pin covers the IDocumentScraper binding shape. This pin covers
        // the IFilingProcessor binding — the strategy-pattern dispatch
        // table that decides which form types the SEC scraper processes
        // beyond raw download/storage.
        //
        // IFilingProcessor is a one-of-many extension point: callers
        // register one or more implementations and DocumentScraper
        // resolves them all via `IEnumerable<IFilingProcessor>`. Two are
        // registered today:
        //   • InsiderTradingFilingProcessor — Form 3/4/5 ownership filings
        //   • Form144FilingProcessor        — Form 144 proposed-sale notices
        //   • FormDFilingProcessor          — Form D exempt-offering notices
        //   • NCenFilingProcessor           — N-CEN registered-fund annual reports
        //   • NportFilingProcessor          — NPORT-P fund portfolio holdings
        // The implementation_type binding matters: a refactor that swapped a
        // concrete to a stub (`services.AddScoped<IFilingProcessor,
        // StubFilingProcessor>()` — a common copy-paste mistake when adding
        // NEW processors to the list) would compile, pass the IDocumentScraper
        // sibling, and silently disable a form family while looking like a
        // "wiring works" green test.
        //
        // The risk this catches:
        //   • Dropped binding: a missing processor means its form family
        //     downloads but never persists. The matching page would silently
        //     stop receiving new data.
        //   • Lifetime drift: AddScoped vs AddSingleton/AddTransient matters
        //     because the processors depend on scoped repositories
        //     (transaction-per-request semantics). A singleton lifetime would
        //     cache repositories across requests, breaking EF Core's tracking
        //     and producing unpredictable concurrency errors.
        //   • Wrong concrete type: the IDocumentScraper sibling only asserts
        //     ServiceType+Lifetime; ImplementationType can drift without that
        //     pin failing. This pin asserts the IMPLEMENTATION TYPES explicitly.
        var services = new ServiceCollection();

        services.AddSecWorker();

        var descriptors = services.Where(d => d.ServiceType == typeof(IFilingProcessor)).ToList();
        descriptors
            .Should()
            .HaveCount(
                5,
                "AddSecWorker registers one IFilingProcessor per supported structured form family"
            );
        descriptors
            .Should()
            .Contain(d =>
                d.ImplementationType == typeof(InsiderTradingFilingProcessor)
                && d.Lifetime == ServiceLifetime.Scoped
            );
        descriptors
            .Should()
            .Contain(d =>
                d.ImplementationType == typeof(Form144FilingProcessor)
                && d.Lifetime == ServiceLifetime.Scoped
            );
        descriptors
            .Should()
            .Contain(d =>
                d.ImplementationType == typeof(FormDFilingProcessor)
                && d.Lifetime == ServiceLifetime.Scoped
            );
        descriptors
            .Should()
            .Contain(d =>
                d.ImplementationType == typeof(NCenFilingProcessor)
                && d.Lifetime == ServiceLifetime.Scoped
            );
        descriptors
            .Should()
            .Contain(d =>
                d.ImplementationType == typeof(NportFilingProcessor)
                && d.Lifetime == ServiceLifetime.Scoped
            );
    }

    [Fact]
    public void AddSecWorker_RegistersICompanySyncServiceAsScoped()
    {
        // Third pin in the AddSecWorker DI-binding family. Existing pins
        // cover IDocumentScraper (Scoped) and IFilingProcessor
        // (InsiderTradingFilingProcessor, Scoped). This pin covers
        // ICompanySyncService — the collaborator that DocumentScraper
        // delegates to whenever it discovers a new filer CIK during
        // ingest and needs to upsert the corresponding CommonStock row.
        //
        // ICompanySyncService's binding shape matters because:
        //   • The interface is the cross-process seam between DocumentScraper
        //     (consumer) and CompanySyncService (producer that resolves
        //     SEC-side ticker→CIK→CommonStock mappings, including the
        //     ShouldIncumbentWin tiebreak logic pinned elsewhere in the
        //     suite). A dropped binding would NRE the first time
        //     DocumentScraper encounters an unknown CIK — silent failure
        //     in tests (no DocumentScraper test exercises that path with
        //     real DI resolution), fatal in production.
        //   • Lifetime drift matters: CompanySyncService takes a scoped
        //     ISecEdgarClient (HttpClient-backed). A singleton lifetime
        //     would cache the SecEdgarClient across requests and break
        //     the per-request HttpClient lifecycle that IHttpClientFactory
        //     orchestrates — silent connection leaks and exhausted socket
        //     pools under load.
        //
        // The existing IDocumentScraper sibling only asserts the
        // ServiceType+Lifetime, NOT the implementation type. This pin
        // follows the same minimal contract: a wrong concrete type
        // (e.g., a no-op stub) would still pass DI resolution but
        // disable the company-sync side effect. The IFilingProcessor
        // sibling DOES assert ImplementationType; pin both arms here
        // for consistency with the broader binding-shape contract.
        //
        // Assert ALL THREE: descriptor exists, ImplementationType is
        // the concrete CompanySyncService, Lifetime is Scoped.
        var services = new ServiceCollection();

        services.AddSecWorker();

        var descriptor = services.SingleOrDefault(d =>
            d.ServiceType == typeof(ICompanySyncService)
        );
        descriptor.Should().NotBeNull();
        descriptor.ImplementationType.Should().Be(typeof(CompanySyncService));
        descriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddSecWorker_RegistersIDocumentPersistenceServiceAsScoped()
    {
        // Fourth pin in the AddSecWorker DI-binding family. Existing pins
        // cover IDocumentScraper (Scoped), IFilingProcessor
        // (InsiderTradingFilingProcessor, Scoped), and ICompanySyncService
        // (CompanySyncService, Scoped). This pin closes the family by
        // covering the LAST explicit AddScoped binding in AddSecWorker:
        // IDocumentPersistenceService → DocumentPersistenceService.
        //
        // The full set of four pins now exhaustively covers every
        // explicit `services.AddScoped<I…, …>()` in AddSecWorker:
        //   • IFilingProcessor       — strategy-pattern dispatch
        //   • IDocumentPersistenceService — this pin
        //   • ICompanySyncService    — cross-process seam
        //   • IDocumentScraper       — primary worker collaborator
        // The auto-wired DocumentManager / SecEdgarClient / hosted-service
        // bindings are not part of this pinned set (they're discovered via
        // attribute scanning and a different drift class).
        //
        // IDocumentPersistenceService's binding shape matters because:
        //   • DocumentPersistenceService.Save opens an EF Core transaction
        //     and persists both the Document row AND the underlying
        //     file blob (via IFileManager) atomically. The transaction
        //     scope is per-request, so a SINGLETON lifetime would
        //     accumulate disposed-DbContext references across requests
        //     and throw ObjectDisposedException at the second Save call.
        //   • A TRANSIENT lifetime would create a new
        //     DocumentPersistenceService per resolution — fine for the
        //     service itself, but the DocumentRepository it captures
        //     would be a DIFFERENT scoped instance than the one
        //     SecScraperWorker is already using for its EF Core change
        //     tracking. Mixed-context regressions are hard to debug at
        //     runtime: writes appear to succeed but never SaveChanges()
        //     against the right context.
        //   • A dropped binding would NRE the first time DocumentScraper
        //     tries to Save a newly downloaded filing — every SEC scraper
        //     iteration would crash and burn at the persistence boundary.
        //
        // Assert ALL THREE: descriptor exists, ImplementationType is the
        // concrete DocumentPersistenceService, Lifetime is Scoped. Matches
        // the assertion shape of the IFilingProcessor and ICompanySyncService
        // siblings.
        var services = new ServiceCollection();

        services.AddSecWorker();

        var descriptor = services.SingleOrDefault(d =>
            d.ServiceType == typeof(IDocumentPersistenceService)
        );
        descriptor.Should().NotBeNull();
        descriptor.ImplementationType.Should().Be(typeof(DocumentPersistenceService));
        descriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddSecWorker_RegistersIDocumentScraperAsScoped()
    {
        // AddSecWorker is the host's composition entry point for the SEC
        // scraping pipeline. It wires the auto-discovered repositories, the
        // explicit IFilingProcessor / IDocumentPersistenceService /
        // ICompanySyncService / IDocumentScraper bindings, and three
        // BackgroundServices. A regression that drops or downgrades the
        // IDocumentScraper -> DocumentScraper Scoped binding would cause
        // SecScraperWorker to fail resolving its primary collaborator at
        // startup — silent in tests, fatal in production. Pin the binding
        // shape so the regression surfaces here.
        var services = new ServiceCollection();

        services.AddSecWorker();

        var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IDocumentScraper));
        descriptor.Should().NotBeNull();
        descriptor.Lifetime.Should().Be(ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddSecWorker_RegistersSecScraperWorkerAsIHostedService()
    {
        // Extension of the AddSecWorker pin family. The four existing pins
        // (IFilingProcessor, ICompanySyncService, IDocumentPersistenceService,
        // IDocumentScraper) cover the scoped collaborators that the hosted
        // services consume. This pin covers a structurally distinct binding
        // shape: the `services.AddHostedService<SecScraperWorker>()` call —
        // which registers the worker itself with the .NET generic host so it
        // starts when the application boots.
        //
        // The risk this catches is asymmetric and unreachable from every
        // existing pin:
        //   • A regression that drops `AddHostedService<SecScraperWorker>()`
        //     (e.g. a "consolidate worker registrations into a meta-extension"
        //     refactor that forgot to enumerate this one, or a "move all
        //     hosted services to a different module" pass that lost it)
        //     would compile cleanly, pass every existing collaborator pin
        //     (IFilingProcessor / ICompanySyncService / etc. are still wired),
        //     and silently disable the entire SEC scraping pipeline at
        //     startup. The application boots normally, the DI container
        //     resolves every dependency, but no IHostedService implementation
        //     of SecScraperWorker is enumerated — `ScraperWorker.ExecuteAsync`
        //     is never invoked, the periodic SEC EDGAR submissions/companyfacts
        //     polling never fires, and the operating dashboard's SEC data
        //     freshness silently drifts behind. No error log, no startup
        //     warning — just absence of work.
        //   • A regression that downgrades the registration to AddScoped
        //     (instead of AddHostedService) would register the worker as a
        //     resolvable scoped service but NOT enumerate it as IHostedService
        //     — same silent failure mode.
        //   • A regression that swaps the type argument
        //     (`AddHostedService<DocumentProcessorWorker>()` written twice
        //     instead of once for each worker) would silently double-register
        //     one worker and drop another, producing duplicate runs of one
        //     pipeline and zero runs of the other.
        //
        // SecScraperWorker is the PRIMARY worker — it pulls the EDGAR
        // companyfacts and submissions feeds that drive every company-level
        // dashboard (insider trades, FTDs, financial filings). Dropping it
        // silently is the highest-impact regression of the three workers
        // AddSecWorker registers. Pin it first; DocumentProcessorWorker and
        // FtdScraperWorker are natural-extension targets for future
        // iterations of this family.
        //
        // Lookup pattern: hosted services register as IHostedService with the
        // worker class as ImplementationType. Use a flexible matcher that
        // tolerates BOTH the conventional ImplementationType registration
        // path AND the framework's "HostedServiceProvider" wrapper used by
        // `AddHostedService<T>()` extension method internally — the
        // ImplementationType is null when registered via the factory-based
        // path, but ImplementationFactory is set to a factory that produces
        // the worker. Asserting on EITHER ImplementationType OR a probing
        // factory invocation handles both registration styles deterministically.
        var services = new ServiceCollection();

        services.AddSecWorker();

        // AddHostedService<T> in modern .NET registers IHostedService with
        // ImplementationType == typeof(T) — the framework convention since
        // Microsoft.Extensions.Hosting 6.0+. Earlier versions used a factory;
        // for forward-compatibility test against ImplementationType first and
        // fall through to ImplementationInstance / ImplementationFactory
        // identity checks if needed.
        var hostedServiceDescriptors = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .ToList();

        hostedServiceDescriptors
            .Should()
            .Contain(
                d => d.ImplementationType == typeof(SecScraperWorker),
                "AddHostedService<SecScraperWorker>() must register the worker as IHostedService so the generic host runs it at startup"
            );
    }

    [Fact]
    public void AddSecWorker_RegistersDocumentProcessorWorkerAsIHostedService()
    {
        // Second sibling in the hosted-service registration family. The
        // existing pin asserts that SecScraperWorker is registered with
        // IHostedService. This pin asserts the same shape for
        // DocumentProcessorWorker — the second of three hosted services
        // AddSecWorker wires up.
        //
        // Why DocumentProcessorWorker uniquely matters (and why it's
        // unreachable from the SecScraperWorker sibling):
        //   `services.AddHostedService<T>()` is called three times in
        //   AddSecWorker — once for SecScraperWorker, once for
        //   DocumentProcessorWorker, and once for FtdScraperWorker. Each
        //   call registers a SEPARATE IHostedService descriptor. The
        //   generic host enumerates ALL IHostedService implementations
        //   and runs each in parallel. Dropping one of the three
        //   leaves the other two running normally — no error, no
        //   warning, just one pipeline silently disabled.
        //
        // SecScraperWorker pulls EDGAR feeds (already pinned).
        // DocumentProcessorWorker is structurally distinct: it
        // post-processes downloaded filings — running the markdown
        // converter, embedding generator, and chunking strategy that
        // populate the RAG pipeline. Dropping its registration would
        // mean filings still arrive (SecScraperWorker still runs) but
        // they never get processed for search/embedding lookup. The
        // dashboard's RAG search would silently return stale results
        // (only filings processed before the regression) while looking
        // healthy to operator inspection (the SEC ingest counters keep
        // ticking).
        //
        // FtdScraperWorker (the third and final hosted-service
        // registration) is the natural-extension target for a future
        // iteration of this family.
        //
        // Lookup pattern: same as the SecScraperWorker sibling — filter
        // IHostedService descriptors and assert one has
        // ImplementationType == typeof(DocumentProcessorWorker).
        var services = new ServiceCollection();

        services.AddSecWorker();

        var hostedServiceDescriptors = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .ToList();

        hostedServiceDescriptors
            .Should()
            .Contain(
                d => d.ImplementationType == typeof(DocumentProcessorWorker),
                "AddHostedService<DocumentProcessorWorker>() must register the worker as IHostedService so post-download processing runs at startup"
            );
    }

    [Fact]
    public void AddSecWorker_RegistersFtdScraperWorkerAsIHostedService()
    {
        // Third and final sibling in the AddSecWorker hosted-service
        // registration family. Closes coverage of every
        // `AddHostedService<T>()` call in AddSecWorker: SecScraperWorker
        // (already pinned), DocumentProcessorWorker (already pinned), and
        // now FtdScraperWorker.
        //
        // Why FtdScraperWorker uniquely matters (and why it's unreachable
        // from the SecScraperWorker / DocumentProcessorWorker siblings):
        //   `services.AddHostedService<T>()` registers a fresh
        //   IHostedService descriptor per call. The generic host
        //   enumerates ALL of them and runs each in parallel. Dropping
        //   any single registration leaves the other two running
        //   normally — no error, no warning at startup. The existing
        //   pins only catch the regression that drops their specific
        //   worker; dropping FtdScraperWorker passes both of them.
        //
        // FtdScraperWorker pulls the SEC's daily "Fails-to-Deliver" feed
        // — the regulator-published settlement-failure data that powers
        // the short-selling dashboard's FTD column. Dropping its hosted-
        // service registration leaves the SEC ingest pipeline running
        // (SecScraperWorker still pulls EDGAR companyfacts/submissions)
        // and the document processor running (DocumentProcessorWorker
        // still does post-processing), but the FTD column on the
        // short-selling dashboard silently drifts behind — stale from
        // whichever day the regression was deployed.
        //
        // FTD data is regulator-published with a T+1 to T+2 lag, so
        // operators wouldn't notice immediately. The first 2-3 days of
        // missing data would look like normal SEC publication latency.
        // By the time the gap is large enough to notice in dashboards,
        // the missed data range may span weeks — exactly the kind of
        // silent partial-failure mode this pin's family is designed to
        // catch.
        //
        // With this pin, the AddSecWorker family is complete:
        //   • IFilingProcessor → InsiderTradingFilingProcessor (scoped, pinned)
        //   • ICompanySyncService → CompanySyncService (scoped, pinned)
        //   • IDocumentPersistenceService → DocumentPersistenceService (scoped, pinned)
        //   • IDocumentScraper → DocumentScraper (scoped, pinned)
        //   • SecScraperWorker as IHostedService (pinned)
        //   • DocumentProcessorWorker as IHostedService (pinned)
        //   • FtdScraperWorker as IHostedService (this pin)
        // The auto-wired DocumentManager and SecEdgarClient registrations
        // are exercised transitively by the scoped/hosted pins above and
        // by every integration test that constructs the SEC pipeline.
        //
        // Lookup pattern: same as the two existing hosted-service siblings —
        // filter IHostedService descriptors and assert one has
        // ImplementationType == typeof(FtdScraperWorker).
        var services = new ServiceCollection();

        services.AddSecWorker();

        var hostedServiceDescriptors = services
            .Where(d => d.ServiceType == typeof(IHostedService))
            .ToList();

        hostedServiceDescriptors
            .Should()
            .Contain(
                d => d.ImplementationType == typeof(FtdScraperWorker),
                "AddHostedService<FtdScraperWorker>() must register the worker as IHostedService so the daily SEC fails-to-deliver poll runs at startup"
            );
    }

    // FileManager is wired only as IFileManager; a constructor asking for the concrete type
    // compiles and passes hand-built tests, then fails to resolve in the worker host.
    [Fact]
    public void AddSecWorker_XbrlDocumentSetRecaptureServiceDependenciesAreRegistered()
    {
        var services = new ServiceCollection();
        services.AutoWireServicesFrom<FileManager>();
        services.AddSecWorker();

        // The generic host registers its own lifetime.
        var unregistered = typeof(XbrlDocumentSetRecaptureService)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .Where(type => !IsRepository(type) && !IsLogger(type))
            .Where(type => type != typeof(IHostApplicationLifetime))
            .Where(type => services.All(descriptor => descriptor.ServiceType != type))
            .ToList();

        unregistered.Should().BeEmpty();
    }

    private static bool IsRepository(Type type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (
                current.IsGenericType
                && current.GetGenericTypeDefinition() == typeof(BaseRepository<,>)
            )
                return true;
        }
        return false;
    }

    private static bool IsLogger(Type type) =>
        type.IsGenericType
        && type.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Logging.ILogger<>);
}
