using FSDEV.Common.Logger;
using FSDEV.Common.Translations;
using FSDEV.FES.Server.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Catalog;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using Newtonsoft.Json.Linq;
using FesClient = FSDEV.FES.Server.Client.IClient;
using EmtModuleConfig = FSDEV.MOD.Emt.Emt.ModuleConfig.ModuleConfig;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// Starts the workstation part of EMT (FEATURE-2026-002). It is called once at the end of the EMT start and is isolated from it
/// (05 ADR-001): Workstation.Enabled false → nothing is registered; a failing start is logged and the requests are answered with
/// Unavailable, while the error part of EMT keeps running. Nothing here reads the facility structure (BR-03, AC-67).
/// </summary>
public sealed class WorkstationModule
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationModule)}]";

    /// <summary>Always set; without <see cref="Service"/> it answers every allowed request with Unavailable.</summary>
    public WorkstationMessageHandler Handler { get; }
    public WorkstationService? Service { get; }
    public WorkstationListTable? Table { get; }
    public WorkstationSubscriberRegistry Subscribers { get; }

    /// <summary>The codes a user may report (FEATURE-2026-003), on the same index as <see cref="Service"/>; null without <see cref="Service"/>.</summary>
    public IReportCodeScope? ReportScope { get; }

    private WorkstationModule(WorkstationMessageHandler handler, WorkstationService? service, WorkstationListTable? table, WorkstationSubscriberRegistry subscribers, IReportCodeScope? reportScope)
    {
        Handler = handler;
        Service = service;
        Table = table;
        Subscribers = subscribers;
        ReportScope = reportScope;
    }

    /// <summary>
    /// Entry point used by <see cref="EmtServer"/>. Never throws and never fails the EMT start.
    /// </summary>
    /// <returns>The module, or null if the workstations are disabled or could not even register a handler.</returns>
    /// <param name="catalog">The error code catalog of EMT, offered in the window (null = no error codes).</param>
    /// <param name="codeGenerator">Draws the codes of new workstations from the IdManager (null = the code of the request is used).</param>
    /// <param name="locations">
    /// The Locations a workstation can refer to (FEATURE-2026-005); null = the Locations of GroupManager, read through its client. The
    /// GroupManager client is only created when the locations are first needed, so a missing GroupManager never stops the start.
    /// </param>
    public static WorkstationModule? TryStart(IClientController ilp, Client<EmtSession, EmtWebsocket> fsClient, EmtPermissionService permissions, EmtModuleConfig config, ITranslations translations, IClock clock, CatalogStore? catalog = null, IErrorCodeGenerator? codeGenerator = null,
        IWorkstationLocationDirectory? locations = null)
    {
        try
        {
            locations ??= new GroupManagerLocationDirectory(Emt.Constants.Service.APP_NAME, ilp);
            var module = Build(ilp, fsClient, permissions, config.JsonRepresentation, config.LiveUpdateDebounceMs, translations, clock, catalog, codeGenerator, locations);
            if (module is null)
            {
                return null;
            }

            if (!fsClient.TryAddMessageHandler(WorkstationConstants.MESSAGE_HANDLER_ID, module.Handler.HandleMessage))
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Could not add the workstation message handler");
                return null;
            }

            var subscribers = module.Subscribers;
            if (!((FesClient)fsClient).TryAddSessionRemovedHandler(WorkstationConstants.SESSION_REMOVED_HANDLER_ID, (_, oldWebsocket) => subscribers.Remove(oldWebsocket.WebsocketId)))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Could not add the session removed handler, closed websockets are only forgotten when a push fails");
            }

            Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Workstations started ({(module.Handler.IsAvailable ? "available" : "unavailable")})");
            return module;
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Workstations could not be started: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Creates the parts on the given clients without registering the FES handlers (used by <see cref="TryStart"/> and the tests).
    /// </summary>
    /// <returns>null if the block Workstation is missing or disabled; otherwise a module whose handler is in unavailable mode if a step failed.</returns>
    /// <param name="locations">The Locations of GroupManager (FEATURE-2026-005); null = none are known (the tests use a fake).</param>
    internal static WorkstationModule? Build(IClientController ilp, FesClient fesClient, EmtPermissionService permissions, JObject moduleConfig, int debounceMs, ITranslations translations, IClock clock, CatalogStore? catalog = null, IErrorCodeGenerator? codeGenerator = null,
        IWorkstationLocationDirectory? locations = null)
    {
        var config = WorkstationConfig.TryParse(moduleConfig);
        if (!config.Enabled)
        {
            Logging.Log(LogLevel.Info, $"{LOG_PREFIX} Workstation.Enabled is false, the workstations are not started");
            return null;
        }

        var subscribers = new WorkstationSubscriberRegistry();

        try
        {
            if (TryCreateParts(ilp, fesClient, permissions, config, debounceMs, translations, clock, catalog, codeGenerator, locations, subscribers, out var service, out var table, out var reportScope))
            {
                return new WorkstationModule(new WorkstationMessageHandler(service, permissions, subscribers, config), service, table, subscribers, reportScope);
            }
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Error while starting the workstations: {exception.Message}");
        }

        Logging.Log(LogLevel.Error, $"{LOG_PREFIX} The workstations are unavailable, every request is answered with Unavailable");
        return new WorkstationModule(new WorkstationMessageHandler(null, permissions, subscribers, config), null, null, subscribers, null);
    }

    private static bool TryCreateParts(IClientController ilp, FesClient fesClient, EmtPermissionService permissions, WorkstationConfig config, int debounceMs, ITranslations translations, IClock clock,
        CatalogStore? catalog, IErrorCodeGenerator? codeGenerator, IWorkstationLocationDirectory? locations, WorkstationSubscriberRegistry subscribers, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkstationService? service, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkstationListTable? table,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkstationReportScope? reportScope)
    {
        service = null;
        table = null;
        reportScope = null;

        var store = new IlpWorkstationStore(ilp);
        if (!store.TryEnsureRoots())
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot create the workstation base states on ILP");
            return false;
        }

        // FEATURE-2026-007: the root of the templates, next to the roots of the workstations
        if (!store.TryEnsureTemplateRoot())
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot create the root of the workstation templates on ILP");
            return false;
        }

        if (!store.TryLoadAll(out var records))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot read the workstations from ILP");
            return false;
        }

        if (!store.TryLoadTemplates(out var loadedTemplates))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot read the workstation templates from ILP");
            return false;
        }

        var index = new WorkstationIndex();
        index.Load(records);
        var templates = new WorkstationTemplateIndex();
        templates.Load(loadedTemplates);
        WarnAboutBrokenLinks(records, templates);

        // the AMF table checks no permissions, so it only gets a client that does
        var tableClient = new AuthorizingFesClient(fesClient, Guid.Parse(WorkstationConstants.Tables.WORKSTATION_LIST), userId => permissions.HasPermission(userId, WorkstationConstants.Permissions.READ));
        var listTable = new WorkstationListTable(config);
        if (!listTable.Initialize(tableClient, translations, debounceMs))
        {
            return false;
        }

        listTable.Load(index.GetAll());

        var workstations = new WorkstationService(store, index, permissions, config, clock, catalog, codeGenerator, locations, templates);
        workstations.AddObserver(listTable);
        workstations.AddObserver(new WorkstationPushService(new FesWorkstationSender(fesClient), subscribers, workstations.CanRead, config, locations, workstations.ResolveTemplateName));

        Logging.Log(LogLevel.Info, $"{LOG_PREFIX} {index.Count} workstations and {templates.Count} templates loaded");
        service = workstations;
        table = listTable;
        reportScope = new WorkstationReportScope(index, config);
        return true;
    }

    /// <summary>
    /// FEATURE-2026-007: a workstation using a template that does not exist, or whose codes are not the ones of its template, can only come
    /// from a change of ILP by hand (05 § Logging). It is only logged, nothing is repaired: saving such a workstation asks for a valid template.
    /// </summary>
    private static void WarnAboutBrokenLinks(IEnumerable<WorkstationRecord> workstations, WorkstationTemplateIndex templates)
    {
        foreach (var workstation in workstations)
        {
            if (workstation.TemplateId is not Guid templateId)
            {
                continue;
            }

            if (!templates.TryGet(templateId, out var template))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX}[{nameof(WarnAboutBrokenLinks)}] Workstation {workstation.Code} ({workstation.Id}) uses template {templateId}, which does not exist");
            }
            else if (!workstation.ErrorCodeIds.ToHashSet().SetEquals(template.ErrorCodeIds))
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX}[{nameof(WarnAboutBrokenLinks)}] Workstation {workstation.Code} ({workstation.Id}) does not have the error codes of its template {template.Name} ({templateId})");
            }
        }
    }
}
