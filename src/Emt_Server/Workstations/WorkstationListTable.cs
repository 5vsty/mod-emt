using FSDEV.AMF.Controls.CSharpControls.Table;
using FSDEV.Common.Logger;
using FSDEV.Common.Translations;
using FSDEV.MOD.Emt.Emt.Workstations;
using IClient = FSDEV.FES.Server.Client.IClient;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// The table of the Workstations page (07 §4, model 8a008fdb-…): a manual AMF table filled from <see cref="WorkstationIndex"/> and
/// updated after every successful change (debounced like the EMT tables). The labels of hall and floor are built by the backend from the
/// stored position and Workstation.HallLabels / FloorLabels (05 ADR-004 step 4); no structure is read. Row id = WorkstationId.
/// </summary>
public class WorkstationListTable : IWorkstationObserver
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationListTable)}]";

    public const string CODE = "Code";
    public const string NAME = "Name";
    public const string TYPE_ID = "TypeId";
    public const string HALL_FLOOR = "HallFloor";
    public const string HALL = "Hall";
    public const string PLACED = "Placed";
    public const string STATUS = "Status";
    public const string ACTIVE = "Active";
    public const string POS_HALL = "PosHall";
    public const string POS_FLOOR = "PosFloor";
    public const string POS_X = "PosX";
    public const string POS_Y = "PosY";
    public const string POS_Z = "PosZ";
    public const string VERSION = "Version";

    private readonly WorkstationConfig Config;
    private ManualDictTable? Table;

    public WorkstationListTable(WorkstationConfig config)
    {
        Config = config;
    }

    /// <summary>No CSV export (BR-24): no column is used for CSV. Only code and name are searched as full text.</summary>
    public static List<ColumnDefinitionAttribute> GetColumns() =>
    [
        new(false, CODE),
        new(false, NAME),
        new(false, TYPE_ID, true),
        new(false, HALL_FLOOR, true),
        new(false, HALL, true),
        new(false, PLACED, true),
        new(false, STATUS, true),
        new(false, ACTIVE, true),
        new(false, POS_HALL, true),
        new(false, POS_FLOOR, true),
        new(false, POS_X, true),
        new(false, POS_Y, true),
        new(false, POS_Z, true),
        new(false, VERSION, true),
    ];

    /// <summary>
    /// One row. Without a position HallFloor, Hall and PosHall are "" and the numeric Pos* columns are 0 (one type per column for sorting);
    /// the frontend uses Placed to tell them apart.
    /// Placed and Active are the strings "True"/"False": the AMF multiselect offers the values as value.ToString() and the frontend sends
    /// those strings back, which only match string cells (ConcreteValuesFilter); WorkstationManager.vue relies on it.
    /// </summary>
    public static Dictionary<string, object> ToRow(WorkstationRecord workstation, WorkstationConfig config)
    {
        var position = workstation.Position;
        return new()
        {
            [CODE] = workstation.Code,
            [NAME] = workstation.Name,
            [TYPE_ID] = workstation.TypeId,
            [HALL_FLOOR] = config.GetHallFloorLabel(position),
            [HALL] = config.GetHallLabel(position),
            [PLACED] = ToFilterText(position is not null),
            [STATUS] = workstation.Status.ToWire(),
            [ACTIVE] = ToFilterText(workstation.Active),
            [POS_HALL] = position?.Hall ?? string.Empty,
            [POS_FLOOR] = position?.Floor ?? 0,
            [POS_X] = position?.X ?? 0d,
            [POS_Y] = position?.Y ?? 0d,
            [POS_Z] = position?.Z ?? 0,
            [VERSION] = workstation.Version,
        };
    }

    /// <summary>"True" / "False", as bool.ToString().</summary>
    public static string ToFilterText(bool value) => value ? bool.TrueString : bool.FalseString;

    /// <param name="fesClient">The client of the table; it has to be the authorizing client, the table checks no permissions itself.</param>
    public bool Initialize(IClient fesClient, ITranslations translations, int debounceMs)
    {
        if (!ManualDictTable.TryCreateManualTable(Guid.Parse(WorkstationConstants.Tables.WORKSTATION_LIST), GetColumns(), fesClient, translations, out var table))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Error while trying to create the workstation table.");
            return false;
        }

        table.LiveFrontendUpdates = true;
        table.UseDebounceTimer = true;
        table.SetUpdateDebounce(TimeSpan.FromMilliseconds(debounceMs));
        Table = table;
        return true;
    }

    public void Load(IEnumerable<WorkstationRecord> workstations)
    {
        foreach (var workstation in workstations)
        {
            Upsert(workstation);
        }
    }

    public bool ContainsRow(Guid workstationId) => Table?.ContainsRow(workstationId) ?? false;

    public void OnWorkstationChanged(Guid workstationId, WorkstationRecord? workstation, WorkstationChangeType changeType)
    {
        if (changeType == WorkstationChangeType.Deleted || workstation is null)
        {
            _ = Table?.TryRemoveRow(workstationId, out _);
            return;
        }

        Upsert(workstation);
    }

    private void Upsert(WorkstationRecord workstation)
    {
        if (Table is null)
        {
            return;
        }

        var row = ToRow(workstation, Config);
        var saved = Table.ContainsRow(workstation.Id) ? Table.TryUpdateRow(workstation.Id, row) : Table.TryAddRow(workstation.Id, row);
        if (!saved)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Could not write the row of workstation {workstation.Code}");
        }
    }
}
