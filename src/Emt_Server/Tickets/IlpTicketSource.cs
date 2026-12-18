using FSDEV.ILP.Intralogistikplattform.SystemState.Client;
using FSDEV.ILP.Intralogistikplattform.SystemState.States;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.CollectionStates;
using FSDEV.ILP.Intralogistikplattform.SystemState.States.PrimitiveStates;
using FSDEV.ILP.Intralogistikplattform.SystemState_Client.Helpers;
using FSDEV.MOD.Emt.Emt.Domain;
using Constants = FSDEV.MOD.Emt.Emt.Constants;

namespace FSDEV.MOD.Emt.Emt_Server.Tickets;

/// <summary>
/// Reads the tickets of the ticketing module from its ILP states (MOD/Ticketing/Tickets/&lt;TicketNumber&gt;, one dictionary per ticket). EMT never writes there.
/// </summary>
public sealed class IlpTicketSource : ITicketSource
{
    private const string TICKET_GUID = "TicketGuid";
    private const string TICKET_ID = "TicketId";
    private const string STATUS = "Status";
    private const string ASSIGNEE_USER_ID = "AssigneeUserId";
    private const string ARCHIVED = "Archived";
    private const string SOURCE_REFERENCE_ID = "SourceReferenceId";

    private readonly IClientController Ilp;

    public IlpTicketSource(IClientController ilp)
    {
        Ilp = ilp;
    }

    public bool TryReadTickets(out List<TicketReference> tickets, out HashSet<Guid> presentGuids)
    {
        tickets = [];
        presentGuids = [];
        if (!Ilp.TryGetState(Constants.Ilp.Paths.TICKETS, out var root) || root is not DictionaryState<StringState, IBaseState> ticketStates)
        {
            return false;
        }

        foreach (var state in ticketStates.Values)
        {
            // lenient: a ticket whose other fields are odd is still there
            if (state is DictionaryState<StringState, IBaseState> ticketState
                && ticketState.TryGetString(TICKET_GUID, out var guidText, logErrors: false)
                && Guid.TryParse(guidText, out var presentGuid))
            {
                _ = presentGuids.Add(presentGuid);
            }

            if (TryParse(state, out var reference))
            {
                tickets.Add(reference);
            }
        }

        return true;
    }

    /// <summary>A ticket without an error id as reference (a free ticket, a ticket of the visualization) is none of ours.</summary>
    private static bool TryParse(IBaseState state, out TicketReference reference)
    {
        reference = default;
        if (state is not DictionaryState<StringState, IBaseState> ticket
            || !ticket.TryGetString(SOURCE_REFERENCE_ID, out var errorIdText, logErrors: false)
            || !Guid.TryParse(errorIdText, out var errorId)
            || !ticket.TryGetString(TICKET_GUID, out var ticketGuidText, logErrors: false)
            || !Guid.TryParse(ticketGuidText, out var ticketGuid)
            || !ticket.TryGetString(TICKET_ID, out var number, logErrors: false)
            || !ticket.TryGetString(STATUS, out var status, logErrors: false))
        {
            return false;
        }

        _ = ticket.TryGetString(ASSIGNEE_USER_ID, out var assigneeText, logErrors: false);
        Guid? assignee = Guid.TryParse(assigneeText, out var assigneeGuid) && assigneeGuid != Guid.Empty ? assigneeGuid : null;
        var archived = ticket.TryGetBool(ARCHIVED, out var archivedValue) && archivedValue;

        reference = new TicketReference(errorId, new TicketSnapshot(ticketGuid, number, status, assignee, archived), ReadDescription(ticket));
        return true;
    }

    /// <summary>The text of the standard field "Description" of the ticket (Values/&lt;field id&gt;); empty when the ticket has none.</summary>
    private static string ReadDescription(DictionaryState<StringState, IBaseState> ticket) =>
        ticket.TryGetValue(new StringState(Constants.Ilp.TicketFields.VALUES), out var valuesState)
        && valuesState is DictionaryState<StringState, IBaseState> values
        && values.TryGetString(Constants.Ilp.TicketFields.DESCRIPTION_FIELD_ID, out var description, logErrors: false)
            ? description?.Trim() ?? string.Empty
            : string.Empty;
}
