using FSDEV.AMF.Controls.CSharpControls.Table;
using FSDEV.Common.Logger;
using FSDEV.Common.Translations;
using FSDEV.MOD.Emt.Emt.Domain;
using FSDEV.MOD.Emt.Emt_Server.Errors;
using FSDEV.MOD.Emt.Emt_Server.Security;
using FSDEV.MOD.Emt.Emt_Server.Storage;
using System.Security.Cryptography;
using System.Text;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using IClient = FSDEV.FES.Server.Client.IClient;

namespace FSDEV.MOD.Emt.Emt_Server.Tables;

/// <summary>
/// The "my errors" list of the report page as an AMF table. AMF tables do not filter rows per user, so every reporter gets an own
/// table: its model id is derived from the user id, only that user may query it, and it holds the same errors as funcGetMyErrors
/// (active, or ended since at most <see cref="Constants.Limits.MY_ERRORS_RECENT_DAYS"/> days). A table is created when the
/// user first asks for it and is updated whenever one of the user's errors changes.
/// </summary>
public class MyErrorsTables : IErrorObserver
{
    private const string LOG_PREFIX = $"[{nameof(MyErrorsTables)}]";
    private const string MODEL_ID_SEED = "FSDEV.MOD.Emt.MyErrors:";

    public const string ERROR_NUMBER = "ErrorNumber";
    public const string NUMBER = "Number";
    public const string REPORTED_AT = "ReportedAt";
    public const string LOCATION_PATH = "LocationPath";

    /// <summary>The name of the workstation the reporter was at (its code without a name); the place for an error without one.</summary>
    public const string WORKSTATION = "Workstation";
    public const string ERROR_CODE = "ErrorCode";
    public const string CODE_TITLE = "CodeTitle";
    public const string SEVERITY = "Severity";
    public const string STATUS = "Status";
    public const string REPORTER_NAME = "ReporterName";
    public const string ASSIGNEE_NAME = "AssigneeName";

    /// <summary>The number of the ticket of the ticketing module that handles the error.</summary>
    public const string TICKET_NUMBER = "TicketNumber";

    /// <summary>The newest remark of the handling side (resolve text); the page shows it as "Anmerkung".</summary>
    public const string NOTE = "Note";
    public const string NO_VALUE = "-";

    public static List<ColumnDefinitionAttribute> GetColumns() =>
    [
        new(true, ERROR_NUMBER),
        new(false, NUMBER, true),
        new(true, REPORTED_AT, true, false, CsvExportFormat.DateTime),
        new(true, LOCATION_PATH),
        new(true, WORKSTATION),
        new(true, ERROR_CODE),
        new(true, CODE_TITLE),
        new(true, SEVERITY),
        new(true, STATUS),
        new(true, REPORTER_NAME),
        new(true, ASSIGNEE_NAME),
        new(true, TICKET_NUMBER),
        new(true, NOTE),
    ];

    public static Dictionary<string, object> ToRow(ErrorRecord error) => new()
    {
        [ERROR_NUMBER] = error.ErrorNumber,
        [NUMBER] = error.Number,
        [REPORTED_AT] = error.ReportedAt,
        [LOCATION_PATH] = Text(error.LocationPath),
        [WORKSTATION] = Text(GetWorkstationOrPlace(error)),
        [ERROR_CODE] = error.ErrorCode,
        [CODE_TITLE] = error.CodeTitle,
        [SEVERITY] = error.Severity.ToWire(),
        [STATUS] = error.Status.ToWire(),
        [REPORTER_NAME] = Text(error.ReporterName),
        [ASSIGNEE_NAME] = Text(error.AssigneeName),
        [TICKET_NUMBER] = Text(error.TicketNumber),
        [NOTE] = Text(error.GetLatestNote()),
    };

    /// <summary>Every column has a filter that offers the values of the rows: a value that is not set is a dash, so the filter does not offer an empty entry.</summary>
    private static string Text(string value) => value.Length == 0 ? NO_VALUE : value;

    private static string GetWorkstationOrPlace(ErrorRecord error) =>
        error.WorkstationName.Length > 0 ? error.WorkstationName : error.WorkstationCode.Length > 0 ? error.WorkstationCode : error.LocationPath;
    private readonly IClient FesClient;
    private readonly EmtPermissionService Permissions;
    private readonly ErrorIndex Index;
    private readonly IClock Clock;
    private readonly ITranslations Translations;
    private readonly int DebounceMs;

    private readonly object Lock = new();
    private readonly Dictionary<Guid, UserTable> TablesByUser = [];

    /// <summary>ManualDictTable cannot list its rows, so the ids are kept alongside (as in ErrorCodeTable).</summary>
    private sealed record UserTable(ManualDictTable Table, HashSet<Guid> RowIds);

    public MyErrorsTables(IClient fesClient, EmtPermissionService permissions, ErrorIndex index, IClock clock, ITranslations translations, int debounceMs)
    {
        FesClient = fesClient;
        Permissions = permissions;
        Index = index;
        Clock = clock;
        Translations = translations;
        DebounceMs = debounceMs;
    }

    /// <summary>The model id of the user's table: the same for a user across restarts, different for every user.</summary>
    public static Guid GetModelId(Guid userId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(MODEL_ID_SEED + userId.ToString("D")));
        return new Guid(hash);
    }

    /// <summary>The errors the user's table shows: open errors first, then newest.</summary>
    public List<ErrorRecord> GetErrorsOf(Guid userId) => Index.GetOfReporter(userId, Clock.UtcNowMs, Constants.Limits.MY_ERRORS_RECENT_DAYS, Constants.Limits.MAX_MY_ERRORS);

    /// <summary>Creates the user's table if needed, brings its rows up to date and returns its model id.</summary>
    public bool TryOpen(Guid userId, out Guid modelId)
    {
        modelId = GetModelId(userId);
        lock (Lock)
        {
            if (!TablesByUser.TryGetValue(userId, out var table))
            {
                var ownerOnly = new AuthorizingFesClient(FesClient, modelId, requester => requester == userId && Permissions.HasPermission(requester, Constants.Permissions.REPORT_ERRORS));
                if (!ManualDictTable.TryCreateManualTable(modelId, GetColumns(), ownerOnly, Translations, out var created))
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Could not create the table of user {userId}");
                    return false;
                }

                created.LiveFrontendUpdates = true;
                created.UseDebounceTimer = true;
                created.SetUpdateDebounce(TimeSpan.FromMilliseconds(DebounceMs));
                table = new UserTable(created, []);
                TablesByUser[userId] = table;
            }

            Sync(userId, table);
            return true;
        }
    }

    public void OnErrorChanged(ErrorRecord error, ErrorChangeType changeType)
    {
        lock (Lock)
        {
            if (TablesByUser.TryGetValue(error.ReporterUserId, out var table))
            {
                Sync(error.ReporterUserId, table);
            }
        }
    }

    /// <summary>Makes the rows match <see cref="GetErrorsOf"/>: an error can also leave the list without being deleted (final for too long).</summary>
    private void Sync(Guid userId, UserTable userTable)
    {
        var (table, rowIds) = userTable;
        var errors = GetErrorsOf(userId);
        var wanted = errors.Select(error => error.Id).ToHashSet();

        foreach (var staleId in rowIds.Where(id => !wanted.Contains(id)).ToList())
        {
            _ = table.TryRemoveRow(staleId, out _);
            _ = rowIds.Remove(staleId);
        }

        foreach (var error in errors)
        {
            var row = ToRow(error);
            var saved = table.ContainsRow(error.Id) ? table.TryUpdateRow(error.Id, row) : table.TryAddRow(error.Id, row);
            if (saved)
            {
                _ = rowIds.Add(error.Id);
            }
            else
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Could not write the row of error {error.ErrorNumber} for user {userId}");
            }
        }
    }
}
