using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.Messages;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Workstations;
using System.Diagnostics.CodeAnalysis;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

public interface IWorkstationStore
{
    /// <summary>Creates Emt and Emt/Workstations if they are missing.</summary>
    bool TryEnsureRoots();

    bool TryLoadAll(out List<WorkstationRecord> records);

    bool TryCreate(WorkstationRecord record);

    bool TryUpdate(WorkstationRecord record);

    bool TryDelete(Guid workstationId);

    // ---- FEATURE-2026-007: templates of error codes (05 ADR-02, ADR-03) ----

    /// <summary>
    /// Creates Emt/WorkstationTemplates if it is missing. Separate from <see cref="TryEnsureRoots"/>, which keeps creating exactly the roots of
    /// the workstations.
    /// </summary>
    bool TryEnsureTemplateRoot();

    /// <summary>Every template that can be read; a broken one is skipped. No root yet = no template.</summary>
    bool TryLoadTemplates(out List<WorkstationTemplateRecord> templates);

    bool TryCreateTemplate(WorkstationTemplateRecord template);

    /// <summary>
    /// Writes a changed template (or deletes it) together with the workstations that change because of it in ONE change request, so either
    /// all of them are written or none is (NFR-06; the ILP server checks every change of a request before it applies any).
    /// </summary>
    /// <param name="template">The template as it is to be stored; with <paramref name="delete"/> only its id counts.</param>
    /// <param name="delete">true = the template is deleted.</param>
    /// <param name="workstations">The workstations as they are to be stored (may be empty, e.g. for a rename).</param>
    bool TryApplyTemplateChange(WorkstationTemplateRecord template, bool delete, IReadOnlyList<WorkstationRecord> workstations);
}

/// <summary>
/// Every workstation is its own dictionary at Emt/Workstations/&lt;Id&gt; (07 §6). Only the workstation part of EMT writes these keys.
/// Every nested dictionary gets its key when it is created (the duplicate key lesson of FEATURE-2026-001).
/// FEATURE-2026-007: every template of error codes is its own dictionary at Emt/WorkstationTemplates/&lt;Id&gt;.
/// </summary>
public class IlpWorkstationStore : IWorkstationStore
{
    private const string LOG_PREFIX = $"[{nameof(IlpWorkstationStore)}]";

    private readonly IClientController Ilp;

    public IlpWorkstationStore(IClientController ilp)
    {
        Ilp = ilp;
    }

    public bool TryEnsureRoots()
    {
        var changeRequest = new ChangeRequest(Ilp);
        var missing = 0;

        foreach (var path in new[] { Constants.Ilp.Paths.ROOT, WorkstationConstants.Paths.WORKSTATIONS })
        {
            if (Ilp.TryGetState(path, out var existing))
            {
                if (existing is not DictionaryState<StringState, IBaseState>)
                {
                    Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {path} exists but is not a dictState");
                    return false;
                }

                continue;
            }

            changeRequest.CreateState(new DictionaryState<StringState, IBaseState>(path));
            missing++;
        }

        return missing == 0 || Send(changeRequest, "create the workstation base states");
    }

    public bool TryLoadAll(out List<WorkstationRecord> records)
    {
        records = [];

        if (!Ilp.TryGetState(WorkstationConstants.Paths.WORKSTATIONS, out var state) || state is not DictionaryState<StringState, IBaseState> workstations)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {WorkstationConstants.Paths.WORKSTATIONS} not found or not a dictState");
            return false;
        }

        foreach (var workstationState in workstations.Values)
        {
            if (WorkstationIlpMapper.TryParse(workstationState, out var record))
            {
                records.Add(record);
            }
        }

        return true;
    }

    public bool TryCreate(WorkstationRecord record)
    {
        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.CreateState(WorkstationIlpMapper.ToIlpState(record));
        return Send(changeRequest, $"create workstation {record.Code}");
    }

    public bool TryUpdate(WorkstationRecord record)
    {
        var path = WorkstationConstants.Paths.Of(record.Id);
        if (!Ilp.TryGetState(path, out var state) || state is not DictionaryState<StringState, IBaseState> workstationState)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Workstation {record.Id} not found on ilp: {path}");
            return false;
        }

        WorkstationIlpMapper.ApplyMutableFields(workstationState, record);

        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.ChangeState(workstationState);
        return Send(changeRequest, $"update workstation {record.Code}");
    }

    public bool TryDelete(Guid workstationId)
    {
        var path = WorkstationConstants.Paths.Of(workstationId);
        if (!Ilp.TryGetState(path, out var state))
        {
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} Workstation {workstationId} is already gone from ilp: {path}");
            return true;
        }

        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.DeleteState(state);
        return Send(changeRequest, $"delete workstation {workstationId}");
    }

    public bool TryEnsureTemplateRoot()
    {
        var path = WorkstationConstants.Paths.TEMPLATES;
        if (Ilp.TryGetState(path, out var existing))
        {
            if (existing is DictionaryState<StringState, IBaseState>)
            {
                return true;
            }

            Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryEnsureTemplateRoot)}] {path} exists but is not a dictState");
            return false;
        }

        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.CreateState(new DictionaryState<StringState, IBaseState>(path));
        return Send(changeRequest, "create the root of the workstation templates");
    }

    public bool TryLoadTemplates(out List<WorkstationTemplateRecord> templates)
    {
        templates = [];
        var path = WorkstationConstants.Paths.TEMPLATES;

        if (!Ilp.TryGetState(path, out var state))
        {
            // created by TryEnsureTemplateRoot just before; nothing to load yet
            Logging.Log(LogLevel.Warning, $"{LOG_PREFIX}[{nameof(TryLoadTemplates)}] {path} not found, no templates loaded");
            return true;
        }

        if (state is not DictionaryState<StringState, IBaseState> root)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryLoadTemplates)}] {path} is not a dictState");
            return false;
        }

        foreach (var templateState in root.Values)
        {
            if (WorkstationTemplateIlpMapper.TryParse(templateState, out var template))
            {
                templates.Add(template);
            }
        }

        return true;
    }

    public bool TryCreateTemplate(WorkstationTemplateRecord template)
    {
        var changeRequest = new ChangeRequest(Ilp);
        changeRequest.CreateState(WorkstationTemplateIlpMapper.ToIlpState(template));
        return Send(changeRequest, $"create workstation template {template.Name}");
    }

    public bool TryApplyTemplateChange(WorkstationTemplateRecord template, bool delete, IReadOnlyList<WorkstationRecord> workstations)
    {
        var changeRequest = new ChangeRequest(Ilp);
        var path = WorkstationConstants.Paths.TemplateOf(template.Id);
        var found = Ilp.TryGetState(path, out var state);

        if (delete)
        {
            if (found)
            {
                changeRequest.DeleteState(state!);
            }
            else
            {
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX}[{nameof(TryApplyTemplateChange)}] Template {template.Id} is already gone from ilp: {path}");
            }
        }
        else
        {
            if (!found || state is not DictionaryState<StringState, IBaseState> templateState)
            {
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryApplyTemplateChange)}] Template {template.Id} not found on ilp or not a dictState: {path}");
                return false;
            }

            WorkstationTemplateIlpMapper.ApplyMutableFields(templateState, template);
            changeRequest.ChangeState(templateState);
        }

        foreach (var workstation in workstations)
        {
            var workstationPath = WorkstationConstants.Paths.Of(workstation.Id);
            if (!Ilp.TryGetState(workstationPath, out var existing) || existing is not DictionaryState<StringState, IBaseState> workstationState)
            {
                // nothing is sent: the template must not change without all of its workstations
                Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryApplyTemplateChange)}] Workstation {workstation.Id} not found on ilp: {workstationPath}");
                return false;
            }

            WorkstationIlpMapper.ApplyMutableFields(workstationState, workstation);
            changeRequest.ChangeState(workstationState);
        }

        if (delete && !found && workstations.Count == 0)
        {
            return true;
        }

        return Send(changeRequest, $"{(delete ? "delete" : "change")} workstation template {template.Name} with {workstations.Count} workstations");
    }

    private bool Send(ChangeRequest changeRequest, string description)
    {
        var result = Ilp.SendChangeRequest(changeRequest);
        if (result != ExecutionResponse.SUCCEEDED)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot {description} on ilp: {result}");
            return false;
        }

        return true;
    }
}

/// <summary>Maps a <see cref="WorkstationRecord"/> to the ILP schema of 07 §6 and back.</summary>
internal static class WorkstationIlpMapper
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationIlpMapper)}]";

    internal static class Keys
    {
        public const string ID = "Id";
        public const string CODE = "Code";
        public const string CODE_KEY = "CodeKey";
        /// <summary>Optional (records written before it have none).</summary>
        public const string NAME = "Name";
        public const string ACTIVE = "Active";
        public const string POSITION = "Position";
        public const string DESCRIPTION = "Description";
        /// <summary>The error code ids as one string, separated by ","; optional (records written before it have none).</summary>
        public const string ERROR_CODE_IDS = "ErrorCodeIds";
        /// <summary>The user id or "" for nobody; optional like <see cref="ERROR_CODE_IDS"/>.</summary>
        public const string CURRENT_USER_ID = "CurrentUserId";
        /// <summary>The id of a location of GroupManager or "" for none; optional like <see cref="ERROR_CODE_IDS"/> (FEATURE-2026-005).</summary>
        public const string LOCATION_ID = "LocationId";
        /// <summary>The history as one JSON text (WorkstationHistoryJson); optional like the keys above.</summary>
        public const string HISTORY = "History";
        public const string CREATED_BY = "CreatedBy";
        public const string CREATED_BY_NAME = "CreatedByName";
        public const string CREATED_AT = "CreatedAt";
        public const string CHANGED_BY = "ChangedBy";
        public const string CHANGED_BY_NAME = "ChangedByName";
        public const string CHANGED_AT = "ChangedAt";
        public const string VERSION = "Version";
        public const string CREATE_REQUEST_ID = "CreateRequestId";
        public const string LAST_REQUEST_ID = "LastRequestId";

        /// <summary>FEATURE-2026-007: one of WorkstationConstants.Types.ALL, written once at the creation; missing or '' = EMT. The key TypeId of an earlier schema stays ignored.</summary>
        public const string TYPE = "Type";
        /// <summary>FEATURE-2026-007: the id of a template or "" for none; optional like <see cref="ERROR_CODE_IDS"/>.</summary>
        public const string TEMPLATE_ID = "TemplateId";
        /// <summary>FEATURE-2026-007 (LongState): the version of the last change by a user; missing = <see cref="VERSION"/>.</summary>
        public const string EDIT_VERSION = "EditVersion";
    }

    public static DictionaryState<StringState, IBaseState> ToIlpState(WorkstationRecord record)
    {
        var state = new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.Of(record.Id))
        {
            [new StringState(Keys.ID)] = new StringState(record.Id.ToString()),
            [new StringState(Keys.CODE)] = new StringState(record.Code),
            [new StringState(Keys.CODE_KEY)] = new StringState(record.CodeKey),
            // the type never changes after the creation (BR-04)
            [new StringState(Keys.TYPE)] = new StringState(record.Type),
            [new StringState(Keys.CREATED_BY)] = new StringState(record.CreatedBy.ToString()),
            [new StringState(Keys.CREATED_BY_NAME)] = new StringState(record.CreatedByName),
            [new StringState(Keys.CREATED_AT)] = new LongState(record.CreatedAt),
            [new StringState(Keys.CREATE_REQUEST_ID)] = new StringState(record.CreateRequestId),
        };

        ApplyMutableFields(state, record);
        return state;
    }

    /// <summary>Writes the fields that can change into the state; only values that really differ are written.</summary>
    public static void ApplyMutableFields(DictionaryState<StringState, IBaseState> state, WorkstationRecord record)
    {
        SetIfChanged(state, Keys.NAME, new StringState(record.Name));
        SetIfChanged(state, Keys.ACTIVE, new BoolState(record.Active));
        SetIfChanged(state, Keys.DESCRIPTION, new StringState(record.Description));
        SetIfChanged(state, Keys.ERROR_CODE_IDS, new StringState(string.Join(",", record.ErrorCodeIds)));
        SetIfChanged(state, Keys.CURRENT_USER_ID, new StringState(record.CurrentUserId?.ToString() ?? string.Empty));
        SetIfChanged(state, Keys.LOCATION_ID, new StringState(record.LocationId?.ToString() ?? string.Empty));
        SetIfChanged(state, Keys.TEMPLATE_ID, new StringState(record.TemplateId?.ToString() ?? string.Empty));
        SetIfChanged(state, Keys.EDIT_VERSION, new LongState(record.EditVersion));
        SetIfChanged(state, Keys.HISTORY, new StringState(WorkstationHistoryJson.Serialize(record.History)));
        SetIfChanged(state, Keys.CHANGED_BY, new StringState(record.ChangedBy.ToString()));
        SetIfChanged(state, Keys.CHANGED_BY_NAME, new StringState(record.ChangedByName));
        SetIfChanged(state, Keys.CHANGED_AT, new LongState(record.ChangedAt));
        SetIfChanged(state, Keys.VERSION, new LongState(record.Version));
        SetIfChanged(state, Keys.LAST_REQUEST_ID, new StringState(record.LastRequestId));
        ApplyPosition(state, record);
    }

    /// <summary>No position = no key "Position" (07 §6). An existing position dictionary is changed in place.</summary>
    private static void ApplyPosition(DictionaryState<StringState, IBaseState> state, WorkstationRecord record)
    {
        var positionKey = new StringState(Keys.POSITION);
        var existing = state.TryGetValue(positionKey, out var existingState) ? existingState as DictionaryState<StringState, IBaseState> : null;

        if (record.Position is null)
        {
            if (state.ContainsKey(positionKey))
            {
                _ = state.Remove(positionKey, out _);
            }

            return;
        }

        if (existing is null)
        {
            // the key of the nested dictionary is set right away
            state[positionKey] = ToPositionState($"{WorkstationConstants.Paths.Of(record.Id)}/{Keys.POSITION}", record.Position);
            return;
        }

        SetIfChanged(existing, WorkstationPosition.X_KEY, new DoubleState(record.Position.X));
        SetIfChanged(existing, WorkstationPosition.Y_KEY, new DoubleState(record.Position.Y));
        SetIfChanged(existing, WorkstationPosition.Z_KEY, new IntState(record.Position.Z));
        SetIfChanged(existing, WorkstationPosition.HALL_KEY, new StringState(record.Position.Hall));
        SetIfChanged(existing, WorkstationPosition.FLOOR_KEY, new IntState(record.Position.Floor));
        SetIfChanged(existing, WorkstationPosition.FLOOR_RANGE_KEY, new StringState(record.Position.FloorRange));
    }

    private static DictionaryState<StringState, IBaseState> ToPositionState(string key, WorkstationPosition position) => new(key)
    {
        [new StringState(WorkstationPosition.X_KEY)] = new DoubleState(position.X),
        [new StringState(WorkstationPosition.Y_KEY)] = new DoubleState(position.Y),
        [new StringState(WorkstationPosition.Z_KEY)] = new IntState(position.Z),
        [new StringState(WorkstationPosition.HALL_KEY)] = new StringState(position.Hall),
        [new StringState(WorkstationPosition.FLOOR_KEY)] = new IntState(position.Floor),
        [new StringState(WorkstationPosition.FLOOR_RANGE_KEY)] = new StringState(position.FloorRange),
    };

    internal static void SetIfChanged(DictionaryState<StringState, IBaseState> state, string key, IPrimitiveState value)
    {
        var stateKey = new StringState(key);
        if (state.TryGetValue(stateKey, out var existing) && existing is IPrimitiveState existingPrimitive && existingPrimitive.GetType() == value.GetType() && existingPrimitive.GetValue.Equals(value.GetValue))
        {
            return;
        }

        state[stateKey] = value;
    }

    public static bool TryParse(IBaseState state, [NotNullWhen(true)] out WorkstationRecord? record)
    {
        record = null;

        if (state is not DictionaryState<StringState, IBaseState> dict)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot parse workstation, expecting dictState: {state.Key}");
            return false;
        }

        var allPresent = true;
        allPresent &= dict.TryGetString(Keys.ID, out var id);
        allPresent &= dict.TryGetString(Keys.CODE, out var code);
        allPresent &= dict.TryGetString(Keys.CODE_KEY, out var codeKey);
        allPresent &= dict.TryGetBool(Keys.ACTIVE, out var active);
        allPresent &= dict.TryGetString(Keys.DESCRIPTION, out var description);
        allPresent &= dict.TryGetString(Keys.CREATED_BY, out var createdBy);
        allPresent &= dict.TryGetString(Keys.CREATED_BY_NAME, out var createdByName);
        allPresent &= dict.TryGetLong(Keys.CREATED_AT, out var createdAt);
        allPresent &= dict.TryGetString(Keys.CHANGED_BY, out var changedBy);
        allPresent &= dict.TryGetString(Keys.CHANGED_BY_NAME, out var changedByName);
        allPresent &= dict.TryGetLong(Keys.CHANGED_AT, out var changedAt);
        allPresent &= dict.TryGetLong(Keys.VERSION, out var version);
        allPresent &= dict.TryGetString(Keys.CREATE_REQUEST_ID, out var createRequestId);
        allPresent &= dict.TryGetString(Keys.LAST_REQUEST_ID, out var lastRequestId);

        if (!allPresent)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot parse workstation {state.Key}, a field is missing or has the wrong type");
            return false;
        }

        if (!Guid.TryParse(id, out var workstationId) || !Guid.TryParse(createdBy, out var createdById) || !Guid.TryParse(changedBy, out var changedById))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot parse workstation {state.Key}, one of the id fields is not a guid");
            return false;
        }

        WorkstationPosition? position = null;
        if (dict.TryGetValue(new StringState(Keys.POSITION), out var positionState) && !TryParsePosition(positionState, out position))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} Cannot parse workstation {state.Key}, the position is broken");
            return false;
        }

        record = new WorkstationRecord
        {
            Id = workstationId,
            Code = code,
            CodeKey = codeKey,
            Name = dict.TryGetString(Keys.NAME, out var name) ? name : string.Empty,
            Active = active,
            Position = position,
            Description = description,
            ErrorCodeIds = dict.TryGetString(Keys.ERROR_CODE_IDS, out var errorCodeIds) ? ParseIds(errorCodeIds) : [],
            CurrentUserId = dict.TryGetString(Keys.CURRENT_USER_ID, out var currentUserId) && Guid.TryParse(currentUserId, out var currentUser) && currentUser != Guid.Empty ? currentUser : null,
            LocationId = dict.TryGetString(Keys.LOCATION_ID, out var locationId) && Guid.TryParse(locationId, out var location) && location != Guid.Empty ? location : null,
            // FEATURE-2026-007: written before = EMT, no template, edited last at its current version (07 §5)
            Type = dict.TryGetString(Keys.TYPE, out var type) && !string.IsNullOrWhiteSpace(type) ? type : WorkstationConstants.Types.DEFAULT,
            TemplateId = dict.TryGetString(Keys.TEMPLATE_ID, out var templateId) && Guid.TryParse(templateId, out var template) && template != Guid.Empty ? template : null,
            EditVersion = dict.TryGetLong(Keys.EDIT_VERSION, out var editVersion) ? editVersion : version,
            CreatedBy = createdById,
            CreatedByName = createdByName,
            CreatedAt = createdAt,
            ChangedBy = changedById,
            ChangedByName = changedByName,
            ChangedAt = changedAt,
            Version = version,
            History = dict.TryGetString(Keys.HISTORY, out var history) ? WorkstationHistoryJson.Parse(history) : [],
            CreateRequestId = createRequestId,
            LastRequestId = lastRequestId,
        };
        return true;
    }

    /// <summary>"id,id,…" → ids; parts that are no id are skipped, duplicates removed.</summary>
    internal static List<Guid> ParseIds(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => Guid.TryParse(part, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

    private static bool TryParsePosition(IBaseState state, [NotNullWhen(true)] out WorkstationPosition? position)
    {
        position = null;
        if (state is not DictionaryState<StringState, IBaseState> dict)
        {
            return false;
        }

        var allPresent = true;
        allPresent &= dict.TryGetDouble(WorkstationPosition.X_KEY, out var x);
        allPresent &= dict.TryGetDouble(WorkstationPosition.Y_KEY, out var y);
        allPresent &= dict.TryGetInt(WorkstationPosition.Z_KEY, out var z);
        allPresent &= dict.TryGetString(WorkstationPosition.HALL_KEY, out var hall);
        allPresent &= dict.TryGetInt(WorkstationPosition.FLOOR_KEY, out var floor);
        allPresent &= dict.TryGetString(WorkstationPosition.FLOOR_RANGE_KEY, out var floorRange);
        if (!allPresent)
        {
            return false;
        }

        position = new WorkstationPosition(x, y, z, hall, floor, floorRange);
        return true;
    }
}
