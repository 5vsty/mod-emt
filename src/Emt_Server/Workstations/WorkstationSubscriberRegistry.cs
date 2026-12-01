using System.Collections.Concurrent;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>
/// The websockets that asked for the workstation snapshot with Read-Workstations (05 ADR-005). Only they get pushes; a websocket is
/// forgotten when FES removes it or when its user lost the permission (it has to ask for a snapshot again).
/// </summary>
public class WorkstationSubscriberRegistry
{
    private readonly ConcurrentDictionary<Guid, Guid> UserByWebsocketId = new();

    public int Count => UserByWebsocketId.Count;

    public void Add(Guid websocketId, Guid userId) => UserByWebsocketId[websocketId] = userId;

    public void Remove(Guid websocketId) => _ = UserByWebsocketId.TryRemove(websocketId, out _);

    public bool Contains(Guid websocketId) => UserByWebsocketId.ContainsKey(websocketId);

    public IReadOnlyList<(Guid WebsocketId, Guid UserId)> GetAll() => UserByWebsocketId.Select(entry => (entry.Key, entry.Value)).ToList();
}
