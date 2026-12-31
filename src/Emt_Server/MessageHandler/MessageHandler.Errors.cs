using FSDEV.FES.Server.Client;
using FSDEV.MOD.Emt.Emt;
using FSDEV.MOD.Emt.Emt.Domain;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.MessageHandler;

internal partial class MessageHandler
{
    private void HandleGetReportFormData(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.GET_REPORT_FORM_DATA;
        var result = Errors.GetReportFormData(ctx.session.UserGuid);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["ErrorCodes"] = new JArray(result.Value!.Codes.Select(code => code.ToOptionJson()));
        reply["Locations"] = new JArray(result.Value.Locations.Select(location => location.ToJson()));
        reply["NoActiveCodes"] = result.Value.NoActiveCodes;
        reply["LocationEnabled"] = result.Value.LocationEnabled;
        reply["WorkstationScoped"] = result.Value.WorkstationScoped;
        // FEATURE-2026-006: the reporter's workstation replaces the location (null = none, the form asks for the location as before)
        reply["Workstation"] = result.Value.Workstation is { } workstation ? workstation.ToJson() : JValue.CreateNull();
        Send(ctx, reply);
    }

    private void HandleSubmitError(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.SUBMIT_ERROR;

        if (!message.TryGetGuid("ClientRequestId", out var clientRequestId, out _))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "ClientRequestId"));
            return;
        }

        if (!TryGetOptionalString(message, "LocationId", out var locationId))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "LocationId"));
            return;
        }

        if (!message.TryGetGuid("ErrorCodeId", out var errorCodeId, out _))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "ErrorCodeId"));
            return;
        }

        if (!TryGetOptionalString(message, "Description", out var description))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "Description"));
            return;
        }

        var result = Errors.Submit(ctx.session.UserGuid, clientRequestId, locationId, errorCodeId, description);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["ErrorId"] = result.Value!.Error.Id.ToString();
        reply["ErrorNumber"] = result.Value.Error.ErrorNumber;
        reply["Duplicate"] = result.Value.Duplicate;
        reply["NoManagersConfigured"] = result.Value.NoManagersConfigured;
        Send(ctx, reply);
    }

    private void HandleGetMyErrors(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.GET_MY_ERRORS;
        var result = Errors.GetMyErrors(ctx.session.UserGuid);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["Errors"] = new JArray(result.Value!.Select(error => Errors.ToSummaryJson(error)));

        // the page reads the list only: the per-user table is not opened here, so TableModelId is left out of the reply
        Send(ctx, reply);
    }

    private void HandleDismissMyErrors(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.DISMISS_MY_ERRORS;
        var result = Errors.DismissMyErrors(ctx.session.UserGuid);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["Count"] = result.Value;
        Send(ctx, reply);
    }

    /// <summary>funcAcknowledgeAllErrors (FEATURE-2026-008, 1.3): closes the active errors of the user at the current workstation without a ticket; the reply counts the closed ones and those kept because of a ticket.
    /// WorkstationId is optional (FEATURE-2026-009): the workstation the page showed, an empty text when it showed none; not the current one any more = Conflict, nothing is closed.</summary>
    private void HandleAcknowledgeAllErrors(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.ACKNOWLEDGE_ALL_ERRORS;
        if (!TryGetOptionalString(message, "WorkstationId", out var workstationText))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "WorkstationId"));
            return;
        }

        Guid? expectedWorkstationId = null;
        if (workstationText is not null)
        {
            var workstationId = Guid.Empty;
            if (workstationText.Length > 0 && !Guid.TryParse(workstationText, out workstationId))
            {
                Send(ctx, CreateInvalidPayload(response, token, message, "WorkstationId"));
                return;
            }

            expectedWorkstationId = workstationId;
        }

        var result = Errors.AcknowledgeAll(ctx.session.UserGuid, expectedWorkstationId);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["Closed"] = result.Value!.Closed;
        reply["KeptWithTicket"] = result.Value.KeptWithTicket;
        Send(ctx, reply);
    }

    private void HandleCancelError(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        if (!TryGetErrorId(message, token, out var errorId))
        {
            Send(ctx, CreateInvalidPayload(Constants.Frontend.Responses.CHANGE_ERROR, token, message, "ErrorId"));
            return;
        }

        if (!message.TryGetValue<int>("ExpectedVersion", JTokenType.Integer, out var expectedVersion, out _) || !TryGetOptionalString(message, "Text", out var text))
        {
            Send(ctx, CreateInvalidPayload(Constants.Frontend.Responses.CHANGE_ERROR, token, message, "ExpectedVersion"));
            return;
        }

        SendChangeResponse(ctx, message, token, Errors.Cancel(ctx.session.UserGuid, errorId, expectedVersion, text));
    }

    /// <summary>funcResolveError (FEATURE-2026-007): an error manager resolves an active error; the reason (Text) is optional. Answered with funcResponseChangeError like the cancel.</summary>
    private void HandleResolveError(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        if (!TryGetErrorId(message, token, out var errorId))
        {
            Send(ctx, CreateInvalidPayload(Constants.Frontend.Responses.CHANGE_ERROR, token, message, "ErrorId"));
            return;
        }

        if (!message.TryGetValue<int>("ExpectedVersion", JTokenType.Integer, out var expectedVersion, out _) || !TryGetOptionalString(message, "Text", out var text))
        {
            Send(ctx, CreateInvalidPayload(Constants.Frontend.Responses.CHANGE_ERROR, token, message, "ExpectedVersion"));
            return;
        }

        SendChangeResponse(ctx, message, token, Errors.Resolve(ctx.session.UserGuid, errorId, expectedVersion, text));
    }

    private void HandleGetErrorDetail(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token)
    {
        const string response = Constants.Frontend.Responses.GET_ERROR_DETAIL;

        if (!TryGetErrorId(message, token, out var errorId))
        {
            Send(ctx, CreateInvalidPayload(response, token, message, "ErrorId"));
            return;
        }

        var result = Errors.GetDetail(ctx.session.UserGuid, errorId);
        if (!result.Successful)
        {
            Send(ctx, CreateFailure(response, token, message, result));
            return;
        }

        var reply = CreateResponse(response, token, message, true);
        reply["Error"] = result.Value!.Error.ToSummaryJson(true, result.Value.TicketStatus);
        reply["Events"] = new JArray(result.Value.Error.Events.Select(e => e.ToJson()));
        reply["AllowedActions"] = new JArray(result.Value.AllowedActions.Select(action => action.ToWire()));
        reply["CodeDescription"] = result.Value.CodeDescription;
        // FEATURE-2026-007 feedback 2026-12-16: what the handling side wrote into the field "Description" of the ticket, for the reporter
        reply["TicketDescription"] = result.Value.TicketDescription;
        // feedback 2026-12-31: who handles the ticket, for the reporter
        reply["TicketAssigneeName"] = result.Value.TicketAssigneeName;

        // all errors stay on ILP, there is no archive (Gate 2 condition D-11); the field is part of the contract
        reply["Archived"] = false;
        Send(ctx, reply);
    }

    /// <summary>
    /// funcResponseChangeError: the value is the value of the request (the token the page matches the response with; an older page sent the ErrorId there).
    /// On success and on a conflict the response carries the current error, so the frontend can show what changed (AC-61).
    /// FEATURE-2026-007 D-02: the ErrorId was answered instead of the token, so the page waited for its timeout and showed "not available".
    /// </summary>
    private void SendChangeResponse(in WsMessageContext<EmtSession, EmtWebsocket> ctx, JObject message, JToken token, OperationResult<ErrorRecord> result)
    {
        var response = result.Successful
            ? CreateResponse(Constants.Frontend.Responses.CHANGE_ERROR, token, message, true)
            : CreateFailure(Constants.Frontend.Responses.CHANGE_ERROR, token, message, result);

        if (result.Value is not null)
        {
            response["Error"] = Errors.ToSummaryJson(result.Value);
        }

        Send(ctx, response);
    }
}
