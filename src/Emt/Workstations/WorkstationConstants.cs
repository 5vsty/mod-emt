namespace FSDEV.MOD.Emt.Emt.Workstations;

/// <summary>
/// The contract of the workstation part of EMT (FEATURE-2026-002, 07-api-and-data-contracts).
/// Messages use the EMT id <see cref="Constants.Frontend.EMT_GUID"/>; every function name contains "Workstation".
/// </summary>
public static class WorkstationConstants
{
    public const string MESSAGE_HANDLER_ID = "[WorkstationMessageHandler]";
    public const string SESSION_REMOVED_HANDLER_ID = "[WorkstationSubscriberRegistry]";

    public static class Permissions
    {
        /// <summary>Own scope in Config/Modules/Emt/permissions.json, next to the EMT scope <see cref="Constants.Permissions.SCOPE_ID"/>.</summary>
        public const string SCOPE_ID = "c49b8c1b-b9c9-450a-83a6-267bab01fde2";

        /// <summary>Visible: menu, table, snapshot, detail, pushes.</summary>
        public const string READ = "Read-Workstations";
        public const string CREATE = "Create-Workstations";
        public const string EDIT = "Edit-Workstations";
        public const string DELETE = "Delete-Workstations";

        public static readonly IReadOnlyList<string> ALL = [READ, CREATE, EDIT, DELETE];
    }

    /// <summary>
    /// The code of a new workstation is drawn from this series of the IdManager (e.g. WS10000001), the user does not type it.
    /// Workstations created before keep the code they were given.
    /// </summary>
    public const string CODE_PREFIX = "WS";

    /// <summary>
    /// FEATURE-2026-007 (05 ADR-01): the type of a workstation, chosen when it is created and never changed after. A record without a type
    /// (written before) is <see cref="DEFAULT"/>. Only <see cref="EMT"/> has error codes, a template and an account (05 ADR-05).
    /// vis-emt has the same list in WORKSTATION_TYPES (same order, same casing).
    /// </summary>
    public static class Types
    {
        public const string EMT = "EMT";
        public const string INSTRUCTIONS = "Instructions";
        public const string DEVICE_MANAGER = "DeviceManager";
        public const string NOTIFICATIONS = "Notifications";

        public const string DEFAULT = EMT;

        public static readonly IReadOnlyList<string> ALL = [EMT, INSTRUCTIONS, DEVICE_MANAGER, NOTIFICATIONS];

        /// <summary>One of <see cref="ALL"/>, compared exactly (casing included).</summary>
        public static bool IsKnown(string? type) => type is not null && ALL.Contains(type, StringComparer.Ordinal);
    }

    /// <summary>The history of a workstation (window section "History", shown like DeviceManager's history).</summary>
    public static class History
    {
        /// <summary>Entries kept per workstation; the oldest are dropped.</summary>
        public const int MAX_ENTRIES = 200;

        public const string EVENT_CREATED = "WORKSTATION_HISTORY_CREATED";

        /// <summary>Only shown for a workstation changed before the history existed (no details are known).</summary>
        public const string EVENT_CHANGED = "WORKSTATION_HISTORY_CHANGED";

        /// <summary>Value of the field CurrentUser when the user is not known to UserManager (a translation key, never the id).</summary>
        public const string UNKNOWN_USER = "WORKSTATION_UNKNOWN_USER";

        // FieldName of a change
        public const string NAME = "Name";
        public const string ACTIVE = "Active";
        public const string POSITION = "Position";
        public const string DESCRIPTION = "Description";
        public const string ERROR_CODES = "ErrorCodes";
        public const string CURRENT_USER = "CurrentUser";

        /// <summary>The location of GroupManager (FEATURE-2026-005); old and new value are the names, as DeviceManager writes them.</summary>
        public const string LOCATION = "LocationId";

        /// <summary>FEATURE-2026-007: the template of the workstation; old and new value are the names of the templates at that time ('' = none).</summary>
        public const string TEMPLATE = "Template";

        /// <summary>
        /// FEATURE-2026-007: only next to <see cref="ERROR_CODES"/> in an entry written because the template changed its error codes; old value '',
        /// new value the name of the template.
        /// </summary>
        public const string TEMPLATE_SOURCE = "TemplateSource";
    }

    public static class Tables
    {
        public const string WORKSTATION_LIST = "8a008fdb-f5ab-4089-8157-a9a274413a14";
    }

    public static class Paths
    {
        public const string WORKSTATIONS = $"{Constants.Ilp.Paths.ROOT}/Workstations";

        public static string Of(Guid workstationId) => $"{WORKSTATIONS}/{workstationId}";

        /// <summary>FEATURE-2026-007: the templates of error codes (05 ADR-02); only the workstation part of EMT reads and writes them.</summary>
        public const string TEMPLATES = $"{Constants.Ilp.Paths.ROOT}/WorkstationTemplates";

        public static string TemplateOf(Guid templateId) => $"{TEMPLATES}/{templateId}";
    }

    public static class Config
    {
        public const string WORKSTATION = "Workstation";
        public const string ENABLED = "Enabled";
        public const string HALL_LABELS = "HallLabels";
        public const string FLOOR_LABELS = "FloorLabels";
    }

    public static class Requests
    {
        public const string GET_SNAPSHOT = "funcGetWorkstationSnapshot";
        public const string GET = "funcGetWorkstation";
        public const string CREATE = "funcCreateWorkstation";
        public const string UPDATE = "funcUpdateWorkstation";
        public const string DELETE = "funcDeleteWorkstation";

        /// <summary>The choices of the window: the error codes of the catalog, the users of UserManager and the locations of GroupManager.</summary>
        public const string GET_OPTIONS = "funcGetWorkstationOptions";

        /// <summary>
        /// FEATURE-2026-006: sets the account (created by the window in UserManager) on a workstation that has none yet. Needs Read and Create
        /// or Edit; not in <see cref="ALL"/>, which lists the requests of FEATURE-2026-002.
        /// </summary>
        public const string ASSIGN_ACCOUNT = "funcAssignWorkstationAccount";

        public static readonly IReadOnlyList<string> ALL = [GET_SNAPSHOT, GET, CREATE, UPDATE, DELETE, GET_OPTIONS];

        // FEATURE-2026-007 (07 §2.2): the templates of error codes; not in ALL either

        /// <summary>Every template with the number of workstations using it; needs Read.</summary>
        public const string GET_TEMPLATES = "funcGetWorkstationTemplates";

        /// <summary>Saves the error codes shown in the window as a new template; needs Read and Create or Edit (checked by the service).</summary>
        public const string CREATE_TEMPLATE = "funcCreateWorkstationTemplate";

        /// <summary>Renames a template and/or changes its error codes (written to every workstation using it); needs Read and Edit.</summary>
        public const string UPDATE_TEMPLATE = "funcUpdateWorkstationTemplate";

        /// <summary>Deletes a template; the workstations using it keep their error codes without a template. Needs Read and Edit.</summary>
        public const string DELETE_TEMPLATE = "funcDeleteWorkstationTemplate";
    }

    public static class Responses
    {
        public const string GET_SNAPSHOT = "funcResponseGetWorkstationSnapshot";
        public const string GET = "funcResponseGetWorkstation";
        public const string CREATE = "funcResponseCreateWorkstation";
        public const string UPDATE = "funcResponseUpdateWorkstation";
        public const string DELETE = "funcResponseDeleteWorkstation";
        public const string GET_OPTIONS = "funcResponseGetWorkstationOptions";
        public const string ASSIGN_ACCOUNT = "funcResponseAssignWorkstationAccount";
        public const string GET_TEMPLATES = "funcResponseGetWorkstationTemplates";
        public const string CREATE_TEMPLATE = "funcResponseCreateWorkstationTemplate";
        public const string UPDATE_TEMPLATE = "funcResponseUpdateWorkstationTemplate";
        public const string DELETE_TEMPLATE = "funcResponseDeleteWorkstationTemplate";
    }

    public static class Push
    {
        public const string CHANGED = "funcWorkstationChanged";
    }

    /// <summary>Reason values (07 §3.3); the frontend translates them as WORKSTATION_REASON_&lt;Reason&gt;.</summary>
    public static class Reasons
    {
        public const string FORBIDDEN = Domain.Reasons.FORBIDDEN;
        public const string NOT_FOUND = Domain.Reasons.NOT_FOUND;
        public const string VALIDATION_FAILED = Domain.Reasons.VALIDATION_FAILED;
        public const string CODE_EXISTS = Domain.Reasons.CODE_EXISTS;
        public const string CODE_IMMUTABLE = "CodeImmutable";
        public const string CONFLICT = Domain.Reasons.CONFLICT;
        public const string UNAVAILABLE = Domain.Reasons.UNAVAILABLE;
        public const string INTERNAL = Domain.Reasons.INTERNAL;
    }

    /// <summary>ValidationErrors[].MessageKey (07 §3.3).</summary>
    public static class MessageKeys
    {
        public const string CODE_REQUIRED = "WORKSTATION_CODE_REQUIRED";
        public const string CODE_FORMAT = "WORKSTATION_CODE_FORMAT";
        public const string CODE_EXISTS = "WORKSTATION_CODE_EXISTS";
        public const string POSITION_INVALID = "WORKSTATION_POSITION_INVALID";
        public const string DESCRIPTION_TOO_LONG = "WORKSTATION_DESCRIPTION_TOO_LONG";
        public const string NAME_TOO_LONG = "WORKSTATION_NAME_TOO_LONG";
        public const string ERROR_CODE_UNKNOWN = "WORKSTATION_ERROR_CODE_UNKNOWN";

        /// <summary>A code was added although the workstation then has more than <see cref="Limits.ERROR_CODES_MAX"/> (FEATURE-2026-006).</summary>
        public const string ERROR_CODES_TOO_MANY = "WORKSTATION_ERROR_CODES_TOO_MANY";
        public const string USER_UNKNOWN = "WORKSTATION_USER_UNKNOWN";

        /// <summary>
        /// The user is already the current user of another workstation (BR-02, FEATURE-2026-003); the response names that workstation in
        /// <see cref="Fields.ASSIGNED_WORKSTATION_CODE"/> and <see cref="Fields.ASSIGNED_WORKSTATION_NAME"/>.
        /// </summary>
        public const string USER_ALREADY_ASSIGNED = "WORKSTATION_USER_ALREADY_ASSIGNED";

        /// <summary>A newly set LocationId is not in the Locations of GroupManager (FEATURE-2026-005).</summary>
        public const string LOCATION_NOT_FOUND = "WORKSTATION_LOCATION_NOT_FOUND";

        /// <summary>A LocationId was newly set but the Locations of GroupManager could not be read (FEATURE-2026-005).</summary>
        public const string LOCATION_UNAVAILABLE = "WORKSTATION_LOCATION_UNAVAILABLE";

        /// <summary>The workstation already has another account; <see cref="Requests.ASSIGN_ACCOUNT"/> never replaces it (FEATURE-2026-006).</summary>
        public const string ACCOUNT_ALREADY_SET = "WORKSTATION_ACCOUNT_ALREADY_SET";

        // FEATURE-2026-007 (07 §3, §4)

        /// <summary>Create: Type was sent as null or ''.</summary>
        public const string TYPE_REQUIRED = "WORKSTATION_TYPE_REQUIRED";

        /// <summary>Create: Type is not one of <see cref="Types.ALL"/>.</summary>
        public const string TYPE_INVALID = "WORKSTATION_TYPE_INVALID";

        /// <summary>Update: Type was sent and differs from the type of the workstation.</summary>
        public const string TYPE_IMMUTABLE = "WORKSTATION_TYPE_IMMUTABLE";

        /// <summary>A workstation of a type other than <see cref="Types.EMT"/> cannot have error codes.</summary>
        public const string ERROR_CODES_NOT_ALLOWED = "WORKSTATION_ERROR_CODES_NOT_ALLOWED";

        /// <summary>A workstation of a type other than <see cref="Types.EMT"/> cannot use a template.</summary>
        public const string TEMPLATE_NOT_ALLOWED = "WORKSTATION_TEMPLATE_NOT_ALLOWED";

        /// <summary>A workstation of a type other than <see cref="Types.EMT"/> has no account (create with CurrentUserId, <see cref="Requests.ASSIGN_ACCOUNT"/>).</summary>
        public const string ACCOUNT_NOT_ALLOWED = "WORKSTATION_ACCOUNT_NOT_ALLOWED";

        /// <summary>The template the workstation would use does not exist (any more).</summary>
        public const string TEMPLATE_NOT_FOUND = "WORKSTATION_TEMPLATE_NOT_FOUND";

        /// <summary>The workstation uses a template, the error codes sent are not the ones of the template.</summary>
        public const string ERROR_CODES_FROM_TEMPLATE = "WORKSTATION_ERROR_CODES_FROM_TEMPLATE";

        /// <summary>The name of a template is empty after trimming.</summary>
        public const string TEMPLATE_NAME_REQUIRED = "WORKSTATION_TEMPLATE_NAME_REQUIRED";

        /// <summary>The name of a template is longer than <see cref="TemplateLimits.NAME_MAX_LENGTH"/>.</summary>
        public const string TEMPLATE_NAME_TOO_LONG = "WORKSTATION_TEMPLATE_NAME_TOO_LONG";

        /// <summary>Another template has the same name (trimmed, regardless of the case).</summary>
        public const string TEMPLATE_NAME_EXISTS = "WORKSTATION_TEMPLATE_NAME_EXISTS";

        /// <summary>A template has at least <see cref="TemplateLimits.ERROR_CODES_MIN"/> error code.</summary>
        public const string TEMPLATE_ERROR_CODES_REQUIRED = "WORKSTATION_TEMPLATE_ERROR_CODES_REQUIRED";

        /// <summary>A template has at most <see cref="TemplateLimits.ERROR_CODES_MAX"/> error codes.</summary>
        public const string TEMPLATE_ERROR_CODES_TOO_MANY = "WORKSTATION_TEMPLATE_ERROR_CODES_TOO_MANY";
    }

    /// <summary>Field names used in ValidationErrors[].Field and in the payloads.</summary>
    public static class Fields
    {
        public const string WORKSTATION_ID = "WorkstationId";
        public const string EXPECTED_VERSION = "ExpectedVersion";
        public const string CODE = "Code";
        public const string NAME = "Name";
        public const string ACTIVE = "Active";
        public const string POSITION = "Position";
        public const string DESCRIPTION = "Description";
        public const string ERROR_CODE_IDS = "ErrorCodeIds";
        public const string CURRENT_USER_ID = "CurrentUserId";
        public const string CURRENT_USER_NAME = "CurrentUserName";
        public const string HISTORY = "History";

        /// <summary>The id of a location of GroupManager (FEATURE-2026-005); null = none.</summary>
        public const string LOCATION_ID = "LocationId";

        /// <summary>The name of <see cref="LOCATION_ID"/>, looked up when the workstation is read; '' = none or not known to GroupManager.</summary>
        public const string LOCATION_NAME = "LocationName";

        /// <summary>Only in a response rejected with <see cref="MessageKeys.USER_ALREADY_ASSIGNED"/>: the workstation the user is assigned to.</summary>
        public const string ASSIGNED_WORKSTATION_CODE = "AssignedWorkstationCode";
        public const string ASSIGNED_WORKSTATION_NAME = "AssignedWorkstationName";

        // FEATURE-2026-007 (07 §1, §2)

        /// <summary>One of <see cref="Types.ALL"/>; always in the summary.</summary>
        public const string TYPE = "Type";

        /// <summary>The template the workstation uses; null = its error codes are chosen by hand.</summary>
        public const string TEMPLATE_ID = "TemplateId";

        /// <summary>The current name of <see cref="TEMPLATE_ID"/>, looked up when the workstation is read; '' = none.</summary>
        public const string TEMPLATE_NAME = "TemplateName";

        /// <summary>One WorkstationTemplate in a response.</summary>
        public const string TEMPLATE = "Template";

        /// <summary>Every WorkstationTemplate in the response of <see cref="Requests.GET_TEMPLATES"/>.</summary>
        public const string TEMPLATES = "Templates";

        /// <summary>The number of workstations using a template when the response was made.</summary>
        public const string WORKSTATION_COUNT = "WorkstationCount";

        /// <summary>The workstations written again because a template changed its error codes or was deleted.</summary>
        public const string AFFECTED_WORKSTATION_IDS = "AffectedWorkstationIds";

        /// <summary>A resent create: the response carries what the first request created.</summary>
        public const string DUPLICATE = "Duplicate";
        public const string VERSION = "Version";
    }

    /// <summary>03 § Data constraints v0.4 and 07 §3.3.</summary>
    public static class Limits
    {
        // The code length (1–20) is part of the pattern in CodeNormalizer.
        public const int DESCRIPTION_MAX_LENGTH = 1000;
        public const int NAME_MAX_LENGTH = 100;

        /// <summary>Error codes per workstation: as many as the report page shows. vis-emt has the same number in WORKSTATION_LIMITS.</summary>
        public const int ERROR_CODES_MAX = Constants.Limits.MAX_REPORT_CODES;
        public const int HALL_MAX_LENGTH = 100;
        public const int FLOOR_RANGE_MAX_LENGTH = 30;
        public const int Z_MIN = -10000;
        public const int Z_MAX = 10000;
        public const int FLOOR_MIN = 0;
        public const int FLOOR_MAX = 999;
    }

    /// <summary>FEATURE-2026-007 (03 § Data constraints, 07 §3): vis-emt has the same numbers in WORKSTATION_TEMPLATE_LIMITS.</summary>
    public static class TemplateLimits
    {
        public const int NAME_MAX_LENGTH = 100;
        public const int ERROR_CODES_MIN = 1;

        /// <summary>As many as a workstation may get (<see cref="Limits.ERROR_CODES_MAX"/>).</summary>
        public const int ERROR_CODES_MAX = Limits.ERROR_CODES_MAX;
    }
}
