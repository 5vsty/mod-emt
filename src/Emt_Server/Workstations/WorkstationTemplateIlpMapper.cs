using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Workstations;
using System.Diagnostics.CodeAnalysis;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// FEATURE-2026-007 (07 §5): maps a <see cref="WorkstationTemplateRecord"/> to its dictionary at Emt/WorkstationTemplates/&lt;Id&gt; and back.
/// </summary>
internal static class WorkstationTemplateIlpMapper
{
    private const string LOG_PREFIX = $"[{nameof(WorkstationTemplateIlpMapper)}]";

    internal static class Keys
    {
        public const string ID = "Id";
        public const string NAME = "Name";
        public const string NAME_KEY = "NameKey";
        /// <summary>The error code ids as one string, separated by "," (like the error codes of a workstation).</summary>
        public const string ERROR_CODE_IDS = "ErrorCodeIds";
        public const string CREATED_BY = "CreatedBy";
        public const string CREATED_BY_NAME = "CreatedByName";
        public const string CREATED_AT = "CreatedAt";
        public const string CHANGED_BY = "ChangedBy";
        public const string CHANGED_BY_NAME = "ChangedByName";
        public const string CHANGED_AT = "ChangedAt";
        public const string VERSION = "Version";
        public const string CREATE_REQUEST_ID = "CreateRequestId";
    }

    public static DictionaryState<StringState, IBaseState> ToIlpState(WorkstationTemplateRecord template)
    {
        var state = new DictionaryState<StringState, IBaseState>(WorkstationConstants.Paths.TemplateOf(template.Id))
        {
            [new StringState(Keys.ID)] = new StringState(template.Id.ToString()),
            [new StringState(Keys.CREATED_BY)] = new StringState(template.CreatedBy.ToString()),
            [new StringState(Keys.CREATED_BY_NAME)] = new StringState(template.CreatedByName),
            [new StringState(Keys.CREATED_AT)] = new LongState(template.CreatedAt),
            [new StringState(Keys.CREATE_REQUEST_ID)] = new StringState(template.CreateRequestId),
        };

        ApplyMutableFields(state, template);
        return state;
    }

    /// <summary>Writes the fields that can change into the state; only values that really differ are written.</summary>
    public static void ApplyMutableFields(DictionaryState<StringState, IBaseState> state, WorkstationTemplateRecord template)
    {
        WorkstationIlpMapper.SetIfChanged(state, Keys.NAME, new StringState(template.Name));
        WorkstationIlpMapper.SetIfChanged(state, Keys.NAME_KEY, new StringState(template.NameKey));
        WorkstationIlpMapper.SetIfChanged(state, Keys.ERROR_CODE_IDS, new StringState(string.Join(",", template.ErrorCodeIds)));
        WorkstationIlpMapper.SetIfChanged(state, Keys.CHANGED_BY, new StringState(template.ChangedBy.ToString()));
        WorkstationIlpMapper.SetIfChanged(state, Keys.CHANGED_BY_NAME, new StringState(template.ChangedByName));
        WorkstationIlpMapper.SetIfChanged(state, Keys.CHANGED_AT, new LongState(template.ChangedAt));
        WorkstationIlpMapper.SetIfChanged(state, Keys.VERSION, new LongState(template.Version));
    }

    /// <summary>A template with a missing key, a key of the wrong type or an id that is no guid is not parsed (and logged).</summary>
    public static bool TryParse(IBaseState state, [NotNullWhen(true)] out WorkstationTemplateRecord? template)
    {
        template = null;

        if (state is not DictionaryState<StringState, IBaseState> dict)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryParse)}] Cannot parse workstation template, expecting dictState: {state.Key}");
            return false;
        }

        var allPresent = true;
        allPresent &= dict.TryGetString(Keys.ID, out var id);
        allPresent &= dict.TryGetString(Keys.NAME, out var name);
        allPresent &= dict.TryGetString(Keys.NAME_KEY, out var nameKey);
        allPresent &= dict.TryGetString(Keys.ERROR_CODE_IDS, out var errorCodeIds);
        allPresent &= dict.TryGetString(Keys.CREATED_BY, out var createdBy);
        allPresent &= dict.TryGetString(Keys.CREATED_BY_NAME, out var createdByName);
        allPresent &= dict.TryGetLong(Keys.CREATED_AT, out var createdAt);
        allPresent &= dict.TryGetString(Keys.CHANGED_BY, out var changedBy);
        allPresent &= dict.TryGetString(Keys.CHANGED_BY_NAME, out var changedByName);
        allPresent &= dict.TryGetLong(Keys.CHANGED_AT, out var changedAt);
        allPresent &= dict.TryGetLong(Keys.VERSION, out var version);
        allPresent &= dict.TryGetString(Keys.CREATE_REQUEST_ID, out var createRequestId);

        if (!allPresent)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryParse)}] Cannot parse workstation template {state.Key}, a field is missing or has the wrong type");
            return false;
        }

        if (!Guid.TryParse(id, out var templateId) || templateId == Guid.Empty || !Guid.TryParse(createdBy, out var createdById) || !Guid.TryParse(changedBy, out var changedById))
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX}[{nameof(TryParse)}] Cannot parse workstation template {state.Key}, one of the id fields is not a guid");
            return false;
        }

        template = new WorkstationTemplateRecord
        {
            Id = templateId,
            Name = name,
            // an empty key (edited by hand) is made from the name again, so the name stays unique
            NameKey = nameKey.Length > 0 ? nameKey : WorkstationTemplateRecord.ToNameKey(name),
            ErrorCodeIds = WorkstationIlpMapper.ParseIds(errorCodeIds),
            CreatedBy = createdById,
            CreatedByName = createdByName,
            CreatedAt = createdAt,
            ChangedBy = changedById,
            ChangedByName = changedByName,
            ChangedAt = changedAt,
            Version = version,
            CreateRequestId = createRequestId,
        };
        return true;
    }
}
