# EMT and ticketing: integration plan (draft, December 2026)

Status: **plan only, nothing implemented.** For the product owner, the designer and the owner of the ticketing module (Jan) to decide on.
Source reviewed: `horizon-ticket` workspace (prototype "HORIZON Ticket 4.0.0", backend `repo/MOD/Ticketing`, frontend `repo/VIS/MOD/ticketing`,
branches `ai/horizon-ticket`, state 2026-09-17, review 2026-10-26). Paths below are relative to `horizon-ticket/repo` unless they start with `MOD/emt`.

## 1. Why

Today an EMT manager assigns an error to a user (`ErrorRecord.AssigneeUserId`, select "Assigned to" in the error detail). The designer
review asked whether a user assigns an error or a ticket, and the product owner wants the assignment to go through the ticketing module.
The column "Assigned to" was removed from the error list already (2026-12-01); the select in the detail is still there until this plan is decided.

## 2. What the ticketing module offers (facts from the code)

| Topic | Fact | Where |
|---|---|---|
| Runtime | .NET 8 module on ILP + FES (no REST); frontend plugin `@fsdev/horizon-ticketing` 4.0.0 with local `file:` dependencies, not published | `MOD/Ticketing/src/Ticketing_Server/TicketingServer.cs`, `VIS/MOD/ticketing/package.json` |
| Storage | active tickets are ILP states `MOD/Ticketing/Tickets/<TicketId>`; archived tickets move to MSSQL and their ILP states are deleted | `Ticketing_Server/Constants.cs:13-14`, `IlpTicketRepository.cs` |
| Ticket | own GUID and number (`TI00000001`), type (Fault / Repair / Maintenance), status `Open / InProgress / Done`, **one** assignee user, `Source = Free / Visualization / Notification`, `SourceReferenceId` (a UUID), configurable values (facility, location, reason, measures, error code); no priority, description, comments or attachments | `Ticketing/Models.cs:5-17, 224-241` |
| Create from another module | only the FES command `CreateTicket` from a frontend session (the session user needs ticketing permission `Create`); no backend client, no ILP request contract | `Ticketing_Server/MessageHandler.cs:149-199`, `TicketService.cs:312-316` |
| Create from the UI | event bus `HZT_TICKET_CREATE_FREE` / `HZT_TICKET_CREATE_WITH_PREFILL`; the prefill only carries `{ type, facility, locationIdentifier }`, always as `Source = Visualization`; no event "ticket created", no event "open ticket X" | `VIS/MOD/ticketing/src/events.ts`, `types.ts:234-238`, `index.ts:162-202` |
| Assignment | one user, anyone in UserManager; changing it needs ticketing `Assign` (groups Leitstand, Ticketing-Admin; not Instandhalter) | `TicketService.cs:468-491` |
| Lifecycle | Open → (Accept) InProgress → (Complete) Done, archive as a flag; not configurable | `Models.cs:383-500` |
| Observing tickets | no domain events; the ILP states are readable and subscribable (`Status`, `AssigneeUserId`, `Source`, `SourceReferenceId`) | `IlpTicketRepository.cs:36-44, 286-290` |
| Notifications | the module notifies nobody; it only adds a button "Create ticket" to **every** Notifications type (bridge) | `NotificationsBridge.cs:173-357` |

Two things matter a lot:

* **Which ticketing runs on the site.** Flexlog's WebApplication still ships the *old* packages `@fsdev/ticketing` 5.1.0 / `@fsdev/ticketsystem` 2.2.3
  (`GenerateTicketButton` etc.); the new module forbids importing them. The plan below assumes Jan's new module; with the old one it does not apply.
* **The existing Notifications bridge would mis-map EMT notifications**: it writes the notification's `ReferencedId` (for EMT: the error id) into
  the ticket's *Location* field, links the ticket to the notification instead of the error, and EMT creates several notifications per error, so
  one error could get several tickets (`NotificationTicketMapper.cs:34-37`, `NotificationsBridge.cs:316`). It must not be used for EMT as it is.

## 3. Answers to the designer's questions (target state)

| Question | Answer |
|---|---|
| Is a ticket created automatically when an operator reports an error? | No. The error is the operator's report; a manager decides whether it needs a ticket. Many errors are rejected, cancelled or fixed on the spot. |
| Are errors and tickets separate entities? | Yes. A ticket points back to its error (`Source = Emt`, `SourceReferenceId = error id`); the error shows its ticket (number, assignee, status). |
| Where is the "Create ticket" action? | In the error detail of a manager, in place of today's "Assigned to" select. |
| Is the user assigning an error or a ticket? | A ticket. The assignee shown on the error is the ticket's assignee. |

## 4. Recommended solution (option A): "Create ticket" on the error, the ticket carries the assignment

### 4.1 User flow

1. Operator reports an error (unchanged). Managers are notified (unchanged).
2. A manager opens the error. The "Processing" section shows a button **Create ticket** (instead of the select "Assigned to") while the error
   is open and has no active ticket.
3. The button opens the ticketing draft (adaptive window of the ticketing module), pre-filled: type Fault, facility / location of the error,
   error code, title and description as text, and the link `Source = Emt`, `SourceReferenceId = error id`. The manager picks the assignee there
   and creates the ticket. Assigning and re-assigning from then on happens in ticketing.
4. The error detail shows the linked ticket: number, assignee, ticket status, button **Open ticket**. The error list gets a column "Ticket"
   (number) in place of "Assigned to".
5. When the ticket moves on, the error follows (see 4.3); the reporter sees the progress on the report page and gets EMT notifications as today.

### 4.2 Link and data flow

* **Creation** stays in the ticketing frontend (it checks the ticketing permissions and validation itself). EMT only opens the draft with a
  richer prefill.
* **Back-link without a callback:** the EMT server subscribes to `MOD/Ticketing/Tickets` and picks the tickets with `Source = Emt` and
  `SourceReferenceId = <error id>`. On every change it stores on the error: `TicketGuid`, `TicketId` (number), `TicketStatus`,
  `TicketAssigneeUserId` / name, plus a history entry (ticket created, assignee changed, ticket status changed).
* **Archived tickets** vanish from ILP: EMT keeps the last known state and marks the ticket as archived; it never treats "gone" as "deleted".
* **One active ticket per error:** EMT hides "Create ticket" while a linked ticket exists; if two appear anyway (two managers at the same time),
  EMT shows both and logs a warning.

### 4.3 Status mapping (to be confirmed)

| Ticket | EMT error | Note |
|---|---|---|
| created (Open), with assignee | ACKNOWLEDGED | the error has a handler now |
| InProgress (accepted / started) | IN_PROGRESS | |
| Done | RESOLVED | the reporter is notified "resolved" as today |
| archived | no change | |
| — | REJECTED / CANCELLED | EMT only; if the error has an open ticket, EMT asks whether the ticket stays (ticketing has no "cancelled") |

EMT only moves an error forward automatically, never back; manual EMT actions stay possible for managers (decision needed, see 7).

### 4.4 Notifications

Ticketing notifies nobody, so EMT keeps its per-recipient notifications and takes the assignee from the ticket ("ticket TI… for error ER…
was assigned to you"). The Notifications bridge of ticketing must leave EMT's notification types alone (exclude them by config), otherwise every
EMT notification gets a wrong "Create ticket" button (see 2).

### 4.5 Permissions

Creating the ticket needs ticketing `Create` (and `Assign` to set the assignee); EMT shows the button only to users with `Manage-Errors`.
The site has to give EMT managers the matching ticketing group (Leitstand); technicians who only work on tickets need ticketing `Edit` and
EMT `Manage-Errors` for the error detail, or a read-only error view (decision 7.4).

## 5. Work packages

### 5.1 Ticketing module (owner: Jan) — needed before EMT can start

| # | Change | Why |
|---|---|---|
| T1 | `TicketSource.Emt` (backend enum, frontend type, display text) | link and filter by origin |
| T2 | Prefill event accepts `source`, `sourceReferenceId`, `title`/`text` values and the error code (today only type, facility, location) | EMT opens a filled draft |
| T3 | Event after a ticket was created from a prefill (`HZT_TICKET_CREATED` with `ticketGuid`, `ticketId`, `sourceReferenceId`) and an event "open ticket <guid>" | EMT shows the result at once and opens the ticket; the ILP subscription stays the source of truth |
| T4 | Notifications bridge: list of notification types (or applications) without the "Create ticket" button; exclude EMT | wrong mapping (2) |
| T5 | Fix the open review findings that touch this flow: H1 (assign with only `Create`), M6 (duplicate ticket after a timed-out create), H4 (half-saved edits) | data quality |
| T6 | Decide how EMT locations (DeviceManager / work stations) map to ticketing locations (AllFacilities + `structure.json`) | otherwise the location shows as a raw id |
| T7 | Publish the frontend package (today `file:` dependencies only) and fix the frontend test suite | EMT and the WebApplication must be able to depend on it |

### 5.2 EMT

| # | Change |
|---|---|
| E1 | Backend: subscribe to `MOD/Ticketing/Tickets`, project the tickets of EMT by `SourceReferenceId`, write the ticket fields and history events on the error (ILP mapper, index, tables), tolerant when the module is missing |
| E2 | Backend: status follow-up (4.3) as a normal error change, with notifications to reporter and new assignee |
| E3 | Frontend: error detail — button "Create ticket" (opens the ticketing prefill), ticket block (number, assignee, status, "Open ticket"), remove the assignee select; error list — column "Ticket" |
| E4 | Config: `Ticketing.Enabled`, ticket type and field ids for the prefill, status mapping; EMT works unchanged without ticketing (today's flow stays as fallback) |
| E5 | Old errors with an EMT assignee: show it read-only as "Assigned to (before tickets)"; no migration of data |
| E6 | Tests (projection, mapping, idempotency, archive), handover and README |

### 5.3 Phases

1. **Decide** (PO, designer, Jan): option, status mapping, permissions, which ticketing version runs at the customer. No code.
2. **Ticketing T1, T2, T4** (+ T7 for the build).
3. **EMT read side** (E1, E3 ticket block, E5): tickets created by hand in ticketing with the EMT reference show up on the error.
4. **EMT create side** (E3 button, T3 events) and **status follow-up** (E2).
5. **Remove the EMT assignee** from the UI once a site runs with ticketing; keep it as fallback for sites without ticketing.

## 6. Options not recommended

| Option | Why not |
|---|---|
| B. Ticket automatically for every reported error | needs a new backend create contract in ticketing and a technical user (operators have no ticketing `Create`); creates tickets for errors that are rejected, cancelled or fixed on the spot; contradicts the "manual entry" principle of ticketing (PRD-001) |
| C. Use the existing Notifications bridge as it is | no change in ticketing, but wrong field mapping (error id lands in Location), link to the notification instead of the error, several buttons per error, nothing comes back to EMT; only good for a demo |
| D. The EMT error becomes a ticket type | ticketing has no configurable workflow, no severity, notes or comments and no reporter screen; EMT would lose most of what it does |

## 7. Decisions (product owner, 2026-12-01)

* Option A is the way to go; whether the newest ticketing already has `Source = Emt` is being asked (Jan).
* Jan's ticketing module is used (not the old `@fsdev/ticketing` 5.1.0).
* The error status follows the ticket (4.3).
* Reject / cancel: either the ticket is set to Done, or an error with a ticket can no longer be rejected or cancelled (to be fixed with Jan).
* Technicians work in ticketing (by design), not in the EMT error detail.

## 8. Open decisions (original list)

1. Which ticketing runs at the customer: Jan's new module (this plan) or the old `@fsdev/ticketing` 5.1.0 that the WebApplication ships today?
2. Status follow-up automatic (4.3) or only shown on the error?
3. May an EMT manager still act on the error (acknowledge, resolve) while a ticket is open, or does the ticket drive the status alone?
4. Technicians: do they work in ticketing only (then they need no EMT `Manage-Errors`) or also in the EMT error detail?
5. What happens to the ticket when an error is rejected or cancelled (ticketing has no cancel status)?
6. Location: which value goes into the ticket's location field until work stations exist?
