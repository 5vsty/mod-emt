using FSDEV.Common.Logger;
using FSDEV.FES.Server.Client;
using FSDEV.MOD.Emt.Emt;
using FSDEV.MOD.Emt.Emt.Validation;
using FSDEV.MOD.Emt.Emt.Workstations;
using FSDEV.MOD.Emt.Emt_Server.Security;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Fields = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Fields;
using Reasons = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Reasons;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;
using Responses = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Responses;
using WorkstationPermissions = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Permissions;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// The FES message handler of the workstations, registered next to the EMT handler (05 ADR-007): it only reacts to messages with the
/// EMT id that contain one of the func*Workstation* requests (07 §3.3; FEATURE-2026-007 adds the four of the templates); the EMT handler
/// ignores these keys. The permission is checked
/// at the start of every request (Read; Create/Edit/Delete together with Read). Without a service (the start of the workstations failed)
/// every allowed request is answered with Unavailable (AC-54).
/// </summary>
public class WorkstationMessageHandler
{
    private const string LOG_PREFIX = WorkstationConstants.MESSAGE_HANDLER_ID;

    private delegate JObject RequestHandler(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token);

    private readonly WorkstationService? Service;
    private readonly EmtPermissionService Permissions;
    private readonly WorkstationSubscriberRegistry Subscribers;
    private readonly WorkstationConfig Config;
    private readonly Dictionary<string, (string Response, string[] RequiredPermissions, RequestHandler Handle)> Handlers;

    /// <param name="service">null = unavailable mode.</param>
    public WorkstationMessageHandler(WorkstationService? service, EmtPermissionService permissions, WorkstationSubscriberRegistry subscribers, WorkstationConfig config)
    {
        Service = service;
        Permissions = permissions;
        Subscribers = subscribers;
        Config = config;

        Handlers = new()
        {
            [Requests.GET_SNAPSHOT] = (Responses.GET_SNAPSHOT, [WorkstationPermissions.READ], HandleGetSnapshot),
            [Requests.GET] = (Responses.GET, [WorkstationPermissions.READ], HandleGet),
            [Requests.CREATE] = (Responses.CREATE, [WorkstationPermissions.READ, WorkstationPermissions.CREATE], HandleCreate),
            [Requests.UPDATE] = (Responses.UPDATE, [WorkstationPermissions.READ, WorkstationPermissions.EDIT], HandleUpdate),
            [Requests.DELETE] = (Responses.DELETE, [WorkstationPermissions.READ, WorkstationPermissions.DELETE], HandleDelete),
            [Requests.GET_OPTIONS] = (Responses.GET_OPTIONS, [WorkstationPermissions.READ], HandleGetOptions),
            // Create or Edit is checked by the service (either one is enough)
            [Requests.ASSIGN_ACCOUNT] = (Responses.ASSIGN_ACCOUNT, [WorkstationPermissions.READ], HandleAssignAccount),
            // FEATURE-2026-007 (07 §2.2): the templates of error codes; creating one needs Create or Edit, checked by the service
            [Requests.GET_TEMPLATES] = (Responses.GET_TEMPLATES, [WorkstationPermissions.READ], HandleGetTemplates),
            [Requests.CREATE_TEMPLATE] = (Responses.CREATE_TEMPLATE, [WorkstationPermissions.READ], HandleCreateTemplate),
            [Requests.UPDATE_TEMPLATE] = (Responses.UPDATE_TEMPLATE, [WorkstationPermissions.READ, WorkstationPermissions.EDIT], HandleUpdateTemplate),
            [Requests.DELETE_TEMPLATE] = (Responses.DELETE_TEMPLATE, [WorkstationPermissions.READ, WorkstationPermissions.EDIT], HandleDeleteTemplate),
        };
    }

    public bool IsAvailable => Service is not null;

    public void HandleMessage(in WsMessageContext<EmtSession, EmtWebsocket> messageContext)
    {
        var userId = messageContext.session.UserGuid;

        foreach (var messageToken in messageContext.IncomingMessage)
        {
            if (messageToken is not JObject message
                || !message.TryGetValue(Constants.Frontend.ID, out var idToken) || idToken.Type != JTokenType.String
                || idToken.Value<string>() != Constants.Frontend.EMT_GUID)
            {
                continue;
            }

            foreach (var (requestKey, (responseKey, requiredPermissions, handle)) in Handlers)
            {
                if (!message.TryGetValue(requestKey, out var token))
                {
                    continue;
                }

                messageContext.AddResponse([Handle(messageContext, message, token, userId, requestKey, responseKey, requiredPermissions, handle)]);
                break;
            }
        }
    }

    private JObject Handle(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token, Guid userId, string requestKey, string responseKey, string[] requiredPermissions, RequestHandler handle)
    {
        try
        {
            if (!requiredPermissions.All(permission => Permissions.HasPermission(userId, permission)))
            {
                Logging.Log(LogLevel.Info, $"{LOG_PREFIX} {requestKey} of user {userId} denied");
                return CreateFailure(responseKey, token, Reasons.FORBIDDEN);
            }

            if (Service is null)
            {
                return CreateFailure(responseKey, token, Reasons.UNAVAILABLE);
            }

            return handle(context, message, token);
        }
        catch (Exception exception)
        {
            Logging.Log(LogLevel.Error, $"{LOG_PREFIX} {requestKey} of user {userId} failed: {exception.Message}");
            return CreateFailure(responseKey, token, Reasons.INTERNAL);
        }
    }

    private JObject HandleGetSnapshot(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        var result = Service!.GetSnapshot(context.session.UserGuid);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET_SNAPSHOT, token, result);
        }

        // the websocket gets the pushes from now on (05 ADR-005)
        Subscribers.Add(context.websocket.WebsocketId, context.session.UserGuid);

        // the locations of GroupManager are read once for the whole snapshot, and only when a workstation has one
        var workstations = result.Value!.Workstations;
        var locationName = workstations.Any(workstation => workstation.LocationId is not null) ? Service.GetLocationNameResolver() : null;
        Func<Guid, string?> templateName = Service.ResolveTemplateName;
        var response = CreateResponse(Responses.GET_SNAPSHOT, token, true);
        response["Workstations"] = new JArray(workstations.Select(workstation => workstation.ToSummaryJson(Config, locationName, templateName)));
        return response;
    }

    private JObject HandleGet(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetWorkstationId(message, token, true, out var workstationId))
        {
            return CreateInvalidPayload(Responses.GET, token, Fields.WORKSTATION_ID);
        }

        var result = Service!.Get(context.session.UserGuid, workstationId);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET, token, result);
        }

        var response = CreateResponse(Responses.GET, token, true);
        response["Workstation"] = ToDetailJson(result.Value!);
        return response;
    }

    /// <summary>
    /// Every error code of the catalog with its Active flag (the window offers the active ones and keeps showing a deactivated one the
    /// workstation still has), every user of UserManager and the Locations of GroupManager sorted by name (FEATURE-2026-005). When
    /// GroupManager cannot be read Locations is [] and LocationsAvailable false; the rest of the response is unchanged.
    /// </summary>
    private JObject HandleGetOptions(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        var result = Service!.GetOptions(context.session.UserGuid);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET_OPTIONS, token, result);
        }

        var response = CreateResponse(Responses.GET_OPTIONS, token, true);
        response["ErrorCodes"] = new JArray(result.Value!.ErrorCodes.Select(code => new JObject
        {
            ["ErrorCodeId"] = code.Id.ToString(),
            ["Code"] = code.Code,
            ["Title"] = code.Title,
            ["Active"] = code.Active,
        }));
        response["Users"] = new JArray(result.Value.Users.Select(user => new JObject
        {
            ["UserId"] = user.UserId.ToString(),
            ["DisplayName"] = user.DisplayName,
        }));
        response["Locations"] = new JArray(result.Value.Locations.Select(location => new JObject
        {
            [Fields.LOCATION_ID] = location.Id.ToString(),
            ["Name"] = location.Name,
        }));
        response["LocationsAvailable"] = result.Value.LocationsAvailable;
        // FEATURE-2026-006: logins already taken in UserManager ([] without Create/Edit-Workstations)
        response["Logins"] = new JArray(result.Value.Logins ?? []);
        return response;
    }

    /// <summary>GroupManager is only asked when the workstation has a location.</summary>
    private JObject ToDetailJson(WorkstationRecord workstation)
    {
        var service = Service!;
        return workstation.ToDetailJson(Config, service.ResolveUserName, workstation.LocationId is null ? null : service.GetLocationNameResolver(), service.ResolveTemplateName);
    }

    private JObject HandleCreate(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetRequestId(token, out var clientRequestId))
        {
            return CreateInvalidPayload(Responses.CREATE, token, Requests.CREATE);
        }

        if (!TryReadInput(message, out var input, out var invalidField))
        {
            return CreateInvalidPayload(Responses.CREATE, token, invalidField);
        }

        var result = Service!.Create(context.session.UserGuid, clientRequestId, input);
        if (!result.Successful)
        {
            return CreateFailure(Responses.CREATE, token, result);
        }

        var response = CreateResponse(Responses.CREATE, token, true);
        response["Workstation"] = ToDetailJson(result.Value!.Workstation);
        response["Duplicate"] = result.Value.Duplicate;
        return response;
    }

    private JObject HandleUpdate(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetRequestId(token, out var clientRequestId))
        {
            return CreateInvalidPayload(Responses.UPDATE, token, Requests.UPDATE);
        }

        if (!TryGetWorkstationId(message, token, false, out var workstationId))
        {
            return CreateInvalidPayload(Responses.UPDATE, token, Fields.WORKSTATION_ID);
        }

        if (!message.TryGetValue(Fields.EXPECTED_VERSION, out var versionToken) || versionToken.Type != JTokenType.Integer)
        {
            return CreateInvalidPayload(Responses.UPDATE, token, Fields.EXPECTED_VERSION);
        }

        if (!TryReadInput(message, out var input, out var invalidField))
        {
            return CreateInvalidPayload(Responses.UPDATE, token, invalidField);
        }

        var result = Service!.Update(context.session.UserGuid, clientRequestId, workstationId, versionToken.Value<long>(), input);
        if (!result.Successful)
        {
            return CreateFailure(Responses.UPDATE, token, result);
        }

        var response = CreateResponse(Responses.UPDATE, token, true);
        response["Workstation"] = ToDetailJson(result.Value!);
        return response;
    }

    /// <summary>FEATURE-2026-006: { WorkstationId, CurrentUserId: &lt;id of the new account&gt; }, token = ClientRequestId.</summary>
    private JObject HandleAssignAccount(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetRequestId(token, out var clientRequestId))
        {
            return CreateInvalidPayload(Responses.ASSIGN_ACCOUNT, token, Requests.ASSIGN_ACCOUNT);
        }

        if (!TryGetWorkstationId(message, token, false, out var workstationId))
        {
            return CreateInvalidPayload(Responses.ASSIGN_ACCOUNT, token, Fields.WORKSTATION_ID);
        }

        if (!message.TryGetValue(Fields.CURRENT_USER_ID, out var accountToken) || !TryReadOptionalUserId(accountToken, out var accountUserId) || accountUserId is not Guid account)
        {
            return CreateInvalidPayload(Responses.ASSIGN_ACCOUNT, token, Fields.CURRENT_USER_ID);
        }

        var result = Service!.AssignAccount(context.session.UserGuid, clientRequestId, workstationId, account);
        if (!result.Successful)
        {
            return CreateFailure(Responses.ASSIGN_ACCOUNT, token, result);
        }

        var response = CreateResponse(Responses.ASSIGN_ACCOUNT, token, true);
        response["Workstation"] = ToDetailJson(result.Value!);
        return response;
    }

    private JObject HandleDelete(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetWorkstationId(message, token, false, out var workstationId))
        {
            return CreateInvalidPayload(Responses.DELETE, token, Fields.WORKSTATION_ID);
        }

        var result = Service!.Delete(context.session.UserGuid, workstationId);
        if (!result.Successful)
        {
            return CreateFailure(Responses.DELETE, token, result);
        }

        var response = CreateResponse(Responses.DELETE, token, true);
        response[Fields.WORKSTATION_ID] = workstationId.ToString();
        return response;
    }

    // ---- FEATURE-2026-007: templates (07 §2.2) ----

    /// <summary>Templates: every WorkstationTemplate sorted by name (regardless of the case).</summary>
    private JObject HandleGetTemplates(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        var result = Service!.GetTemplates(context.session.UserGuid);
        if (!result.Successful)
        {
            return CreateFailure(Responses.GET_TEMPLATES, token, result);
        }

        var response = CreateResponse(Responses.GET_TEMPLATES, token, true);
        response[Fields.TEMPLATES] = new JArray(result.Value!.Select(info => info.Template.ToJson(info.WorkstationCount)));
        return response;
    }

    /// <summary>{ Name, ErrorCodeIds }, token = ClientRequestId → Template, Duplicate.</summary>
    private JObject HandleCreateTemplate(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetRequestId(token, out var clientRequestId))
        {
            return CreateInvalidPayload(Responses.CREATE_TEMPLATE, token, Requests.CREATE_TEMPLATE);
        }

        if (!TryReadOptionalText(message, Fields.NAME, out var name))
        {
            return CreateInvalidPayload(Responses.CREATE_TEMPLATE, token, Fields.NAME);
        }

        if (!TryReadErrorCodeIds(message, out var errorCodeIds))
        {
            return CreateInvalidPayload(Responses.CREATE_TEMPLATE, token, Fields.ERROR_CODE_IDS);
        }

        var result = Service!.CreateTemplate(context.session.UserGuid, clientRequestId, name, errorCodeIds);
        if (!result.Successful)
        {
            return CreateFailure(Responses.CREATE_TEMPLATE, token, result);
        }

        var response = CreateResponse(Responses.CREATE_TEMPLATE, token, true);
        response[Fields.TEMPLATE] = result.Value!.Template.ToJson(result.Value.WorkstationCount);
        response[Fields.DUPLICATE] = result.Value.Duplicate;
        return response;
    }

    /// <summary>{ TemplateId, Name?, ErrorCodeIds? } (at least one of the two), token = ClientRequestId → Template, AffectedWorkstationIds.</summary>
    private JObject HandleUpdateTemplate(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetRequestId(token, out _))
        {
            return CreateInvalidPayload(Responses.UPDATE_TEMPLATE, token, Requests.UPDATE_TEMPLATE);
        }

        if (!TryGetTemplateId(message, out var templateId))
        {
            return CreateInvalidPayload(Responses.UPDATE_TEMPLATE, token, Fields.TEMPLATE_ID);
        }

        if (!TryReadOptionalText(message, Fields.NAME, out var name))
        {
            return CreateInvalidPayload(Responses.UPDATE_TEMPLATE, token, Fields.NAME);
        }

        if (!TryReadErrorCodeIds(message, out var errorCodeIds))
        {
            return CreateInvalidPayload(Responses.UPDATE_TEMPLATE, token, Fields.ERROR_CODE_IDS);
        }

        if (name is null && errorCodeIds is null)
        {
            return CreateInvalidPayload(Responses.UPDATE_TEMPLATE, token, Fields.NAME);
        }

        var result = Service!.UpdateTemplate(context.session.UserGuid, templateId, name, errorCodeIds);
        if (!result.Successful)
        {
            return CreateFailure(Responses.UPDATE_TEMPLATE, token, result);
        }

        var response = CreateResponse(Responses.UPDATE_TEMPLATE, token, true);
        response[Fields.TEMPLATE] = result.Value!.Template.ToJson(result.Value.WorkstationCount);
        response[Fields.AFFECTED_WORKSTATION_IDS] = new JArray(result.Value.AffectedWorkstationIds.Select(id => id.ToString()));
        return response;
    }

    /// <summary>{ TemplateId }, token = RequestId → TemplateId, AffectedWorkstationIds.</summary>
    private JObject HandleDeleteTemplate(WsMessageContext<EmtSession, EmtWebsocket> context, JObject message, JToken token)
    {
        if (!TryGetTemplateId(message, out var templateId))
        {
            return CreateInvalidPayload(Responses.DELETE_TEMPLATE, token, Fields.TEMPLATE_ID);
        }

        var result = Service!.DeleteTemplate(context.session.UserGuid, templateId);
        if (!result.Successful)
        {
            return CreateFailure(Responses.DELETE_TEMPLATE, token, result);
        }

        var response = CreateResponse(Responses.DELETE_TEMPLATE, token, true);
        response[Fields.TEMPLATE_ID] = result.Value!.TemplateId.ToString();
        response[Fields.AFFECTED_WORKSTATION_IDS] = new JArray(result.Value.AffectedWorkstationIds.Select(id => id.ToString()));
        return response;
    }

    /// <summary>The field TemplateId: an id string other than the empty guid.</summary>
    private static bool TryGetTemplateId(JObject message, out Guid templateId) =>
        message.TryGetGuid(Fields.TEMPLATE_ID, out templateId, out _) && templateId != Guid.Empty;

    /// <summary>A text field: absent or null = not sent (null), a string = its value; any other JSON type is not a valid payload.</summary>
    private static bool TryReadOptionalText(JObject message, string field, out string? text)
    {
        text = null;
        if (!message.TryGetValue(field, out var token) || token.Type == JTokenType.Null)
        {
            return true;
        }

        if (token.Type != JTokenType.String)
        {
            return false;
        }

        text = token.Value<string>();
        return true;
    }

    // ---- payload ----

    /// <summary>
    /// The editable fields. Absent or null text fields are "not sent"; Position null means "no position". A field with a wrong JSON type
    /// makes the whole request invalid (<paramref name="invalidField"/>), except Position which is reported by the validator.
    /// </summary>
    internal static bool TryReadInput(JObject message, out WorkstationInput input, out string invalidField)
    {
        input = new WorkstationInput();
        invalidField = string.Empty;

        foreach (var field in new[] { Fields.CODE, Fields.NAME, Fields.DESCRIPTION })
        {
            if (message.TryGetValue(field, out var token) && token.Type != JTokenType.String && token.Type != JTokenType.Null)
            {
                invalidField = field;
                return false;
            }
        }

        bool? active = null;
        if (message.TryGetValue(Fields.ACTIVE, out var activeToken) && activeToken.Type != JTokenType.Null)
        {
            if (activeToken.Type != JTokenType.Boolean)
            {
                invalidField = Fields.ACTIVE;
                return false;
            }

            active = activeToken.Value<bool>();
        }

        var positionSent = message.TryGetValue(Fields.POSITION, out var positionToken);
        var positionValid = WorkstationPosition.TryParse(positionToken, out var position);

        if (!TryReadErrorCodeIds(message, out var errorCodeIds))
        {
            invalidField = Fields.ERROR_CODE_IDS;
            return false;
        }

        var currentUserSent = message.TryGetValue(Fields.CURRENT_USER_ID, out var currentUserToken);
        if (!TryReadOptionalUserId(currentUserToken, out var currentUserId))
        {
            invalidField = Fields.CURRENT_USER_ID;
            return false;
        }

        // FEATURE-2026-005: absent = not sent (an update keeps the stored location)
        var locationSent = message.TryGetValue(Fields.LOCATION_ID, out var locationToken);
        if (!TryReadOptionalId(locationToken, out var locationId))
        {
            invalidField = Fields.LOCATION_ID;
            return false;
        }

        // FEATURE-2026-007: Type absent = not sent; null or a string = sent (the service rejects null and '' on create)
        var typeSent = message.TryGetValue(Fields.TYPE, out var typeToken);
        if (typeSent && typeToken!.Type != JTokenType.String && typeToken.Type != JTokenType.Null)
        {
            invalidField = Fields.TYPE;
            return false;
        }

        // FEATURE-2026-007: TemplateId absent = not sent (an update keeps the template); null or "" = no template
        var templateSent = message.TryGetValue(Fields.TEMPLATE_ID, out var templateToken);
        if (!TryReadOptionalId(templateToken, out var templateId))
        {
            invalidField = Fields.TEMPLATE_ID;
            return false;
        }

        input = new WorkstationInput
        {
            Code = GetString(message, Fields.CODE),
            Name = GetString(message, Fields.NAME),
            Active = active,
            Position = position,
            PositionSent = positionSent,
            PositionInvalid = !positionValid,
            Description = GetString(message, Fields.DESCRIPTION),
            ErrorCodeIds = errorCodeIds,
            CurrentUserSent = currentUserSent,
            CurrentUserId = currentUserId,
            LocationSent = locationSent,
            LocationId = locationId,
            TypeSent = typeSent,
            Type = typeSent && typeToken!.Type == JTokenType.String ? typeToken.Value<string>() : null,
            TemplateSent = templateSent,
            TemplateId = templateId,
        };
        return true;
    }

    /// <summary>LocationId, TemplateId: null, "" or the empty guid = none; otherwise an id string. Anything else is not a valid payload.</summary>
    private static bool TryReadOptionalId(JToken? token, out Guid? id)
    {
        id = null;
        if (token is null || token.Type == JTokenType.Null)
        {
            return true;
        }

        if (token.Type != JTokenType.String)
        {
            return false;
        }

        var text = token.Value<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!Guid.TryParse(text, out var parsed))
        {
            return false;
        }

        id = parsed == Guid.Empty ? null : parsed;
        return true;
    }

    /// <summary>ErrorCodeIds: absent or null = not sent; otherwise an array of id strings (duplicates are dropped).</summary>
    private static bool TryReadErrorCodeIds(JObject message, out List<Guid>? ids)
    {
        ids = null;
        if (!message.TryGetValue(Fields.ERROR_CODE_IDS, out var token) || token.Type == JTokenType.Null)
        {
            return true;
        }

        if (token is not JArray array)
        {
            return false;
        }

        ids = [];
        foreach (var item in array)
        {
            if (item.Type != JTokenType.String || !Guid.TryParse(item.Value<string>(), out var id) || id == Guid.Empty)
            {
                ids = null;
                return false;
            }

            if (!ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        return true;
    }

    /// <summary>CurrentUserId: null or "" = nobody; otherwise an id string.</summary>
    private static bool TryReadOptionalUserId(JToken? token, out Guid? userId)
    {
        userId = null;
        if (token is null || token.Type == JTokenType.Null)
        {
            return true;
        }

        if (token.Type != JTokenType.String)
        {
            return false;
        }

        var text = token.Value<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!Guid.TryParse(text, out var parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        userId = parsed;
        return true;
    }

    private static string? GetString(JObject message, string key) =>
        message.TryGetValue(key, out var token) && token.Type == JTokenType.String ? token.Value<string>() : null;

    /// <summary>The token of create and update is the client request id: a non-empty string.</summary>
    private static bool TryGetRequestId(JToken token, out string requestId)
    {
        requestId = token.Type == JTokenType.String ? token.Value<string>() ?? string.Empty : string.Empty;
        return requestId.Trim().Length > 0;
    }

    /// <summary>The field WorkstationId; for funcGetWorkstation the token is the id (07 §3.3).</summary>
    private static bool TryGetWorkstationId(JObject message, JToken token, bool tokenIsId, out Guid workstationId)
    {
        if (message.TryGetGuid(Fields.WORKSTATION_ID, out workstationId, out _) && workstationId != Guid.Empty)
        {
            return true;
        }

        return tokenIsId && token.Type == JTokenType.String && Guid.TryParse(token.Value<string>(), out workstationId) && workstationId != Guid.Empty;
    }

    // ---- responses ----

    private static JObject CreateResponse(string responseKey, JToken token, bool successful) => new()
    {
        [Constants.Frontend.ID] = Constants.Frontend.EMT_GUID,
        [responseKey] = token.DeepClone(),
        ["Successful"] = successful,
    };

    private static JObject CreateFailure(string responseKey, JToken token, string reason)
    {
        var response = CreateResponse(responseKey, token, false);
        response["Reason"] = reason;
        return response;
    }

    private static JObject CreateFailure<T>(string responseKey, JToken token, WorkstationOperationResult<T> result)
    {
        var response = CreateFailure(responseKey, token, result.Reason ?? Reasons.INTERNAL);
        if (result.ValidationErrors.Count > 0)
        {
            response["ValidationErrors"] = new JArray(result.ValidationErrors.Select(error => error.ToJson()));
        }

        if (result.ConflictByName is not null)
        {
            response["ConflictByName"] = result.ConflictByName;
        }

        // BR-02 (FEATURE-2026-003): the workstation the user is already assigned to
        if (result.AssignedWorkstationCode is not null)
        {
            response[Fields.ASSIGNED_WORKSTATION_CODE] = result.AssignedWorkstationCode;
            response[Fields.ASSIGNED_WORKSTATION_NAME] = result.AssignedWorkstationName ?? string.Empty;
        }

        return response;
    }

    /// <summary>A payload that does not fit the contract (wrong type, missing id); the key is the generic EMT key.</summary>
    private static JObject CreateInvalidPayload(string responseKey, JToken token, string field)
    {
        var response = CreateFailure(responseKey, token, Reasons.VALIDATION_FAILED);
        response["ValidationErrors"] = new JArray(new ValidationError(field, ValidationKeys.INVALID).ToJson());
        return response;
    }
}
