# Emt

EMT (Error Messaging Tool) is the backend module for reporting errors that are not conveyor errors (hardware outside the conveyor, anything else).
It owns its own error code catalog, a seven-status error lifecycle with a history, and three permissions. Created from `MOD/PluginBase`.
Design: FEATURE-2026-001 (05-technical-design, 07-api-and-data-contracts in the HORIZON workspace).

## Where the data lives

Everything is stored on ILP, nothing on disk and no database (D-11: no archive).

| ILP path | Owner | Content |
|---|---|---|
| `Config/Modules/Emt/emtConfig.json` | project seed | ModuleConfig, key `e7931f2f-80a5-4c2c-9899-6de5df71256e` |
| `Config/Modules/Emt/permissions.json` | project seed, members written by UserManager | permissions `Report-Errors`, `Manage-Errors`, `Manage-Catalog` in scope `b3c5933c-a4c0-4bdc-ba61-518f6041a89b`, module id `33d46b35-cf3a-4ab4-aa07-d3f58cfe5d7f` |
| `Config/Modules/Emt/errorCodes.json` | EMT | error code catalog (created on first start, with the fixed "other" code) |
| `Config/Modules/Emt/settings.json` | EMT | `RetentionDays` (default 365, at least 30), `OtherCodeEnabled`, `Version` |
| `Emt/Sequence/ErrorNumber` | EMT | last error number that was given out |
| `Emt/Errors/<yyyyMM>/<ErrorId>` | EMT | one dictionary per error, month of the report (UTC) |

Only EMT writes the keys `Emt/*` and `Config/Modules/Emt/{errorCodes,settings}.json`. Run exactly one instance per site (ILP has no compare-and-set).
Errors that reached a final status (`CLOSED`, `REJECTED`, `CANCELLED`) are removed by the retention job after `RetentionDays`.
Errors that are not final, including `RESOLVED`, are never removed. Add `Config/Modules/Emt/permissions.json` to `PermissionConfigPaths` of UserManager.

## ModuleConfig

`src/Emt/ModuleConfig/defaultModuleConfig.json` holds the defaults; `ModuleVersion` and `ModuleInstanceName` have to come from ILP.
The module is **inactive by default** (`Active: false`): it then only sends `LoadModule` to the frontend. The ModuleConfig is sent to every frontend session.

| Field | Default |
|---|---|
| `Active` | `false` |
| `TranslationsPath` | `""` (table headers are not translated) |
| `Retention.CleanupIntervalHours` | `24` |
| `Location.FdfVersion` / `ProjectPath` / `SelectableAreaTypes` | `1` / `Config/project.json` / `[]` (all area types) |
| `ErrorNumber.Prefix` / `MinDigits` | `EMT-` / `6` (only the counter of the errors of earlier versions; new numbers come from the IdManager, series `ER`) |
| `List.LiveUpdateDebounceMs` | `1000` |
| `ReportPage.TileFields` | what a tile of the operator page shows, in this order, at most 3 of `Title`, `Code`, `Status`, `ReportedAt`, `ErrorNumber` (the last three belong to the newest open error of the code); default `["Status", "Title"]` (the status chip above the title); unknown names are ignored, an empty list gives the default |
| `ReportPage.ColoredTiles` | statuses in which a tile of the operator page takes the colour of the status (`StatusColors`) as background; in any other status it stays white; default `["NEW", "ACKNOWLEDGED", "IN_PROGRESS"]` |
| `ReportPage.UserGuide` | own PDFs of the site behind the button "User guide" of the operator page (without them the guides that come with the frontend module are opened): one path per language (`de`, `en`, `fr`, `cz`, `it`, `pl`) and `default` for the others, e.g. `{ "default": "/docs/guide.pdf", "de": "/docs/guide.de.pdf" }`; default `{}`. The files lie in the folder FES serves (`dist`) and must be on the same address as Horizon; a file that is missing is skipped. **FES serves them without a login: no internal information in the PDF** |
| `StatusColors` | the colour of a status on every screen (error list, error detail, operator tiles and table), so a status always looks alike; one entry per status, the name of a tone: `neutral`, `info`, `success`, `warning` or `error` (any other entry, e.g. own colours such as `{ "Background": "#...", "Text": "#..." }`, is ignored by the frontend and the default tone of that status is used); a missing status keeps its default (NEW success = green, ACKNOWLEDGED warning, IN_PROGRESS info, RESOLVED / CLOSED / REJECTED / CANCELLED neutral) |

## Notifications

With `Notifications.Enabled: true` and a valid `Notifications.FacilityId` (a facility group of the Notifications module) in `emtConfig.json`, every change of an error creates one notification **for each person concerned** (`Notifications_Client`, application name `Emt`). A person only sees the own notifications (the Notifications module filters by recipient).

| Change | Who is told (never the person who made the change) |
|---|---|
| New error | every user with Manage-Errors, except the reporter |
| Assigned / handler changed | the new handler ("assigned to you"), the reporter ("handler is ...") |
| Status, note, severity | the reporter and the handler |
| Reporter cancels an error nobody works on | every user with Manage-Errors |

A recipient must still have the permission (reporter: Report-Errors or Manage-Errors; handler/manager: Manage-Errors).

| Item | Value |
|---|---|
| Notification types | `EMT_NOTIF_NEW_ERROR_<SEVERITY>` (icon of the severity), `EMT_NOTIF_ASSIGNED`, `EMT_NOTIF_ASSIGNEE_CHANGED`, `EMT_NOTIF_STATUS_CHANGED`, `EMT_NOTIF_NOTE_ADDED`, `EMT_NOTIF_SEVERITY_CHANGED`, created on first use; message key = type without the severity; texts use `$_prop{Name}` placeholders |
| Custom fields | `ErrorNumber`, `ErrorCode`, `CodeTitle` (+ `_de`, `_en`), `LocationPath`, `ActorName`, `Detail` (+ `_de`, `_en`), `Severity` |
| Referenced id | the error id |
| Buttons | "Open" opens the error in EMT for the person who pressed it; "OK" moves the notification of that person to the history |
| Archive | all earlier notifications of an error when it is closed, rejected or cancelled (the notifications of that change stay until "OK"); a resolved error keeps them |

The work runs in the background in the order of the changes (`NotificationObserver`), so a slow or missing Notifications module never delays a report. The result is kept on the error: `NotificationId` (the ids of the active notifications, separated by `;`) and `NotificationState` (`None`, `Active`, `Archived`, `Failed`). EMT starts and works without the Notifications module.

**Fail-closed:** EMT only creates notifications if the Notifications server says it knows recipients (ILP `Notifications/Capabilities/Recipients`). An older Notifications module would show them to everybody, so EMT creates none and logs a warning.

Site setup of the Notifications module: the translations of EMT (`VIS/emt/src/translation/languages`) must be in its `TranslationsPath`; the three scopes of its permissions need a group each in `groups.json`; either set `ActiveNotifications.RowClickButton: "OPEN"` (a click on the row opens the error) or put `BUTTONS` into `ActiveNotifications.Columns` to show the buttons.

Note: the config in ILP is created by ConfigurationManager only once; to switch the notifications on for an existing site the `Notifications` values must be changed in ILP as well, not only in the json file.

## The reporter page

A user with only `Report-Errors` sees tiles (one per error code, coloured by the status of the newest own error) and a small table of the own errors: message, reported at, status, remark. The page is always the reporter's view; somebody who also has `Manage-Errors` (e.g. an admin) gets the manager actions in the error list, not here.

* **Remark (`Anmerkung`)**: the newest note of the handling side, or the text of a status action (resolve, reject, ...), see `ErrorRecord.GetLatestNote()`. What the reporter wrote when cancelling is not a remark. Column `Note` of `ErrorListTable` and of the own errors table.
* **Acknowledge all (`funcDismissMyErrors`)**: the button on the report page was removed (2026-12-01); the backend function stays (it hides the reporter's resolved and final errors from the reporter's page, sets `ReporterDismissedAt`, changes nothing else).
* **Error detail of a manager (2026-12-01)**: no status buttons, no assignee and no severity selection any more; the status will follow the ticket (see `docs/TICKETING-INTEGRATION-PLAN.md`). The button "Create ticket" is the place of that link and does nothing yet. Cancelling the report asks for a reason; the reporter cancels the own report and an error manager any report, both only while the error is new. The description shown is the current description of the error code in the catalog (`CodeDescription` of `funcResponseGetErrorDetail`), so a change in the catalog shows on every error of the code.

## Error codes and error numbers

The code of a new error code (`EC10000001`) and the number of a new error (`ER10000001`) come from the IdManager (`IdManager_Client`, series `EC` and `ER`, registered on first use). Without an answer of the IdManager nothing is created. Errors of earlier versions keep `EMT-000001…`.
Every numeric field that EMT reads from ILP is read tolerant (`IlpNumberReading`): a long with a small value comes back as an int.

## Handover

See [docs/HANDOVER-2026-11.md](docs/HANDOVER-2026-11.md) (merge order, dependencies, configuration, pitfalls, smoke test) and `docs/examples/`.

## Workstations

FEATURE-2026-002 adds a register of workstations with a point on the hall drawing. The code lives in `src/Emt/Workstations/` and
`src/Emt_Server/Workstations/`; it is started by `WorkstationModule.TryStart` at the end of the EMT start and is isolated from it
(a failing start is logged, every workstation request is then answered with `Unavailable`, the error part keeps running).

| Item | Value |
|---|---|
| Switch | ModuleConfig block `Workstation.Enabled`, **default `false`** (nothing registered, nothing written to ILP). EMT `Active: false` disables it too |
| Config | `Workstation.HallLabels` (`{ "Halle102": "Hall 2" }`), `FloorLabels` (`{ "Halle102": { "1": "OG" } }`) |
| Permissions | own scope `c49b8c1b-b9c9-450a-83a6-267bab01fde2` in `Config/Modules/Emt/permissions.json`: `Read-Workstations`, `Create-Workstations`, `Edit-Workstations`, `Delete-Workstations` (Create/Edit/Delete also need Read). The three EMT permissions stay in scope `b3c5933c-…` |
| Messages | id `33d46b35-…` (EMT), handled by an own FES handler: `funcGetWorkstationSnapshot`, `funcGetWorkstation`, `funcCreateWorkstation`, `funcUpdateWorkstation`, `funcDeleteWorkstation`; templates (FEATURE-2026-007): `funcGetWorkstationTemplates`, `funcCreateWorkstationTemplate`, `funcUpdateWorkstationTemplate`, `funcDeleteWorkstationTemplate`; push `funcWorkstationChanged` only to websockets that asked for the snapshot and still have Read |
| Table | AMF model `8a008fdb-f5ab-4089-8157-a9a274413a14` (no CSV), served only to users with Read |

| ILP path | Owner | Content |
|---|---|---|
| `Emt/Workstations/<Id>` | EMT | one dictionary per workstation; `Position` `{X, Y, Z, Hall, Floor, FloorRange}` is absent when not placed; `Type` (missing or `""` = `EMT`), `TemplateId` (`""` = none), `EditVersion` (missing = `Version`) |
| `Emt/WorkstationTemplates/<Id>` | EMT | one dictionary per error-code template: `Id`, `Name`, `NameKey`, `ErrorCodeIds` (`"id,id"`), `CreatedBy`, `CreatedByName`, `CreatedAt`, `ChangedBy`, `ChangedByName`, `ChangedAt`, `Version`, `CreateRequestId`; the root is created at the start |

The position is chosen in the "Workstation" view mode of the Visualization and saved with `funcCreateWorkstation` / `funcUpdateWorkstation` (`Position` null removes it); the backend only checks types and ranges. The workstations never read the
facility structure (`Config/structure.json`, `Config/project.json`, IlpParser). The seed files in `src/Emt/ModuleConfig/DefaultConfigJson/`
contain the block (enabled, as a sample for a site) and the scope with the four permissions; putting them on ILP is done per site.

### Error codes of a workstation and the report page (FEATURE-2026-003)

- **One workstation per user**: `funcCreateWorkstation` / `funcUpdateWorkstation` reject a user who is already the current user of another
  workstation (active or not) with `ValidationFailed`, `ValidationErrors: [{ Field: "CurrentUserId", MessageKey: "WORKSTATION_USER_ALREADY_ASSIGNED" }]`
  and `AssignedWorkstationCode` / `AssignedWorkstationName`. Only a newly set or changed user is checked: removing the user or saving
  with the same user always works (old data with a user on two workstations stays readable). An error code may be on several workstations.
- **Report page**: a user who is the current user of an active workstation gets only its active codes in `funcGetReportFormData`
  (never "other"), with `WorkstationScoped: true`; `funcSubmitError` rejects any other code with `Reason: "ErrorCodeNotAssigned"` (no error,
  no notification). Users at no active workstation, and every user while `Workstation.Enabled` is `false`, get every code as before
  (`WorkstationScoped: false`). The user always comes from the session; the reporter needs no workstation permission.
- **Fail closed**: with `Workstation.Enabled: true` but workstations that could not be started (ILP not readable), the report form and the
  report answer `Unavailable` for **every** user until EMT is restarted with working workstations (a warning is logged at the start). The
  error list and handling errors are not affected.

### Workstation types and error-code templates (FEATURE-2026-007)

- **Type**: every workstation has a `Type` from a fixed list in code (`WorkstationConstants.Types`): `EMT`, `Instructions`, `DeviceManager`,
  `Notifications`. `funcCreateWorkstation` without `Type` creates an `EMT` workstation; `null`/`""` is rejected with `WORKSTATION_TYPE_REQUIRED`,
  an unknown value with `WORKSTATION_TYPE_INVALID`. The type cannot be changed (`WORKSTATION_TYPE_IMMUTABLE`); workstations saved before
  this feature have no key and are `EMT`. Only `EMT` workstations may have error codes, a template or an account
  (`WORKSTATION_ERROR_CODES_NOT_ALLOWED`, `WORKSTATION_TEMPLATE_NOT_ALLOWED`, `WORKSTATION_ACCOUNT_NOT_ALLOWED`, the last one also in
  `funcAssignWorkstationAccount`). The type is not an access boundary: no new permission.
- **Templates**: named sets of 1–8 error codes. `funcGetWorkstationTemplates` needs Read, `funcCreateWorkstationTemplate` Read + (Create or
  Edit) and is idempotent by its token (`Duplicate: true`), `funcUpdateWorkstationTemplate` / `funcDeleteWorkstationTemplate` need Read + Edit.
  The name is trimmed, 1–100 characters and unique ignoring case. New codes of a template must exist and be active; codes already in it stay
  even when they are locked or deleted. Templates have no `ExpectedVersion`: the last save wins.
- **Link**: an `EMT` workstation with a `TemplateId` gets the codes of the template, copied into its own `ErrorCodeIds` in template order, so
  the report page keeps reading only the workstation. Sending other `ErrorCodeIds` is rejected with `WORKSTATION_ERROR_CODES_FROM_TEMPLATE`,
  a template that does not exist (also one deleted while the form was open) with `WORKSTATION_TEMPLATE_NOT_FOUND`. In `funcUpdateWorkstation`
  a missing `TemplateId` keeps the link and `null`/`""` removes it (the codes stay). Summary and detail carry `Type`, `TemplateId`, `TemplateName`.
- **Propagation**: changing the codes of a template writes the template and every linked workstation whose codes differ, deleting a template
  writes the delete and removes the link from every linked workstation (codes stay), each in **one** ChangeRequest. If ILP rejects it nothing
  is changed and the request answers `Unavailable`. Every written workstation gets a history entry (`ErrorCodes` + `TemplateSource`, or
  `Template` T → "" on delete, user = the template editor) and a `funcWorkstationChanged` push; `AffectedWorkstationIds` lists them. Sending
  the same codes again writes nothing. A rename writes only the template; linked workstations are pushed with the new `TemplateName`
  without being written.
- **EditVersion**: propagation raises `Version` but keeps `EditVersion`. `funcUpdateWorkstation` answers `Conflict` only when
  `ExpectedVersion < EditVersion` or `ExpectedVersion > Version`, so a form opened before a template change can still be saved. Create,
  update and account assignment set `EditVersion` to the new `Version`.
- **Start**: links to a template that is missing on ILP are only logged as warnings; such a workstation keeps its codes and must be saved
  without the template (or with another one).

## Chat about errors

The reporter of an error and the managers can write to each other about it: one conversation per open error, shared by all managers. The code
lives in `src/Emt/Chat/` and `src/Emt_Server/Chat/`; it is started by `ChatModule.TryStart` at the end of the EMT start and is isolated from it
(a failing start is logged, every chat request is then answered with `Unavailable`, the error part keeps running).

The core only knows "topics" (id, title, owner, open or not). Everything about errors is in `Chat/Integration/`, and only that folder may use the
other parts of EMT, so the core can be moved to another module later.

| Topic | Rule |
|---|---|
| Switch | ModuleConfig block `Chat.Enabled`; missing = off. An existing site does not get the key by itself: the default config is written to ILP only once |
| Permissions | the reporter of the error with `Report-Errors`, and everybody with `Manage-Errors`; no permission of its own. Every request checks them again |
| **Deletion** | when an error ends (`RESOLVED`, `CLOSED`, `REJECTED`, `CANCELLED`, also by "Acknowledge all" or by its ticket) its conversation is **deleted at once and for good**. What is left over (EMT was off, ILP refused) is deleted at the start and every `CleanupIntervalHours` |
| Order of the list | the newest first: by the last message; an error without a message by the time it was reported |
| Unread | a badge for both sides. An answer of one manager counts as read for all managers |
| Notifications | with the Notifications module: at most one active "new message" notification per conversation and manager, 5 seconds after the message if it is still unread, without the text of the message. Type `EMT_NOTIF_CHAT_MESSAGE`, translated by the files of `vis-emt` |
| Limits | 1000 characters per message, 500 messages per conversation, 40 quick messages of 200 characters |
| Messages | id `33d46b35-…` (EMT): `funcGetChatConversations`, `funcGetChatMessages`, `funcSendChatMessage`, `funcMarkChatRead`, `funcGetChatQuickMessages`, `funcSaveChatQuickMessages`; pushes `funcChatMessageAdded`, `funcChatConversationChanged` (`Read` / `Deleted`), `funcChatQuickMessagesChanged`, `funcOpenChat` |

| ILP path | Content |
|---|---|
| `Emt/Chat/Conversations/<ErrorId>` | one dictionary per conversation; `Messages/<n>` holds up to 50 messages as one JSON text |
| `Emt/Chat/QuickMessages` | the prepared sentences (one list for the site) and their version |

Rollback: `Chat.Enabled: false` hides the chat and stops the deletion; the data stays on ILP.

## Known limitations

- Notifications are optional and off by default, see "Notifications" above.
- The facility structure is read with the IlpParser, which opens its own ILP connection for every read. The locations are cached for 10 minutes.
- Package versions are the ones available in the local NuGet cache (`FSDEV.FES.Server.Client` 3.7.0, `CSharpControls.Table` 7.2.0, `SystemState_Client` 4.1.0, `Common.Logger` 2.3.0, `UserManager_Client` 6.0.0, `IlpParser` 1.2.0), not the set of `MOD/notifications@develop`.
- The ChangeRequests against a real ILP were only checked against the ILP library in unit tests, not against a running ILP server.

## Build and test

```
dotnet build Emt.sln
dotnet test Emt.sln
```

There is no `nuget.config` in this folder; restore uses the NuGet configuration of the machine.
