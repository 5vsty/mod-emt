using FSDEV.Common.Logger;
using FSDEV.ILP.Intralogistikplattform.SystemState.Client;

namespace FSDEV.MOD.Emt.Emt_Server.Workstations;

/// <summary>One entry of the Locations of GroupManager: id and display name ('' when the group has no name).</summary>
public sealed record WorkstationLocation(Guid Id, string Name);

/// <summary>
/// The locations a workstation can refer to (FEATURE-2026-005): the Locations of GroupManager, the same list DeviceManager offers for
/// Device.LocationId. Only the id is stored with a workstation; the name is looked up here whenever a workstation is read.
/// </summary>
public interface IWorkstationLocationDirectory
{
    /// <returns>false when GroupManager could not be read; <paramref name="locations"/> is then empty.</returns>
    bool TryGetLocations(out IReadOnlyList<WorkstationLocation> locations);
}

/// <summary>Name lookups over one read of a <see cref="IWorkstationLocationDirectory"/>.</summary>
public static class WorkstationLocationNames
{
    /// <summary>
    /// Reads the directory once and returns id → name (null = unknown id). Without a directory, or when GroupManager cannot be read,
    /// every id is unknown. Used for one response or one push, so a snapshot does not read GroupManager once per workstation.
    /// </summary>
    public static Func<Guid, string?> CreateResolver(IWorkstationLocationDirectory? directory)
    {
        if (directory is null || !directory.TryGetLocations(out var locations) || locations.Count == 0)
        {
            return _ => null;
        }

        var names = new Dictionary<Guid, string>();
        foreach (var location in locations)
        {
            names[location.Id] = location.Name;
        }

        return id => names.TryGetValue(id, out var name) ? name : null;
    }
}

/// <summary>Reads the Locations from GroupManager; the seam of <see cref="GroupManagerLocationDirectory"/> (fake in the tests).</summary>
internal interface IGroupManagerLocationSource
{
    bool TryRead(out List<WorkstationLocation> locations, out string errorMessage);
}

/// <summary>
/// <see cref="IWorkstationLocationDirectory"/> over the GroupManager client (NuGet FSDEV.MOD.GroupManager.Client), the way DeviceManager
/// reads its Locations. The client is created on first use; if that fails, or a read fails, the next call creates it again (GroupManager
/// may start after EMT, its config may change). A failure is logged as a warning and never thrown. A successful read is kept for a few
/// seconds only, so a form opened right after a change in GroupManager shows the change.
/// </summary>
public sealed class GroupManagerLocationDirectory : IWorkstationLocationDirectory
{
    private const string LOG_PREFIX = $"[{nameof(GroupManagerLocationDirectory)}]";

    /// <summary>How long a successful read is reused (one snapshot, one save and its push read GroupManager once).</summary>
    public static readonly TimeSpan DEFAULT_CACHE_DURATION = TimeSpan.FromSeconds(2);

    private readonly Func<IGroupManagerLocationSource?> CreateSource;
    private readonly Func<long> NowMs;
    private readonly long CacheDurationMs;
    private readonly object Gate = new();

    private IGroupManagerLocationSource? Source;
    private IReadOnlyList<WorkstationLocation>? Cached;
    private long CachedAtMs;

    /// <param name="applicationName">The name EMT gives itself towards GroupManager.</param>
    public GroupManagerLocationDirectory(string applicationName, IClientController ilp)
        : this(() => GroupManagerClientSource.TryCreate(applicationName, ilp), DEFAULT_CACHE_DURATION, () => Environment.TickCount64)
    {
    }

    internal GroupManagerLocationDirectory(Func<IGroupManagerLocationSource?> createSource, TimeSpan cacheDuration, Func<long> nowMs)
    {
        CreateSource = createSource;
        CacheDurationMs = (long)cacheDuration.TotalMilliseconds;
        NowMs = nowMs;
    }

    public bool TryGetLocations(out IReadOnlyList<WorkstationLocation> locations)
    {
        lock (Gate)
        {
            var now = NowMs();
            if (Cached is not null && now - CachedAtMs < CacheDurationMs)
            {
                locations = Cached;
                return true;
            }

            locations = [];

            if (Source is null)
            {
                try
                {
                    Source = CreateSource();
                }
                catch (Exception exception)
                {
                    Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The GroupManager client could not be created: {exception.Message}");
                    return false;
                }

                if (Source is null)
                {
                    Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The GroupManager client could not be created, the locations are not available");
                    return false;
                }
            }

            List<WorkstationLocation> read;
            string errorMessage;
            bool successful;
            try
            {
                successful = Source.TryRead(out read, out errorMessage);
            }
            catch (Exception exception)
            {
                read = [];
                successful = false;
                errorMessage = exception.Message;
            }

            if (!successful)
            {
                // created again on the next call: the config of GroupManager (LocationsPropertyId) is read when the client is created
                Source = null;
                Cached = null;
                Logging.Log(LogLevel.Warning, $"{LOG_PREFIX} The locations could not be read from GroupManager: {errorMessage}");
                return false;
            }

            Cached = read
                .Where(location => location.Id != Guid.Empty)
                .GroupBy(location => location.Id)
                .Select(group => group.First())
                .ToList();
            CachedAtMs = now;
            locations = Cached;
            return true;
        }
    }

    /// <summary>The real source: the GroupManager client, Locations as GroupManager resolves them from its own LocationsPropertyId.</summary>
    private sealed class GroupManagerClientSource : IGroupManagerLocationSource
    {
        private readonly global::GroupManager_Client.IGroupManagerClient Client;

        private GroupManagerClientSource(global::GroupManager_Client.IGroupManagerClient client)
        {
            Client = client;
        }

        public static IGroupManagerLocationSource? TryCreate(string applicationName, IClientController ilp) =>
            global::GroupManager_Client.GroupManager_Client.TryCreateGroupManagerClient(applicationName, ilp, out var client) ? new GroupManagerClientSource(client) : null;

        public bool TryRead(out List<WorkstationLocation> locations, out string errorMessage)
        {
            locations = [];
            if (!Client.TryGetLocations(out var property, out var error))
            {
                errorMessage = string.IsNullOrEmpty(error) ? "unknown error" : error;
                return false;
            }

            // the whole subtree of the Locations container as one flat list (DeviceManager's BuildNameLookup)
            locations = (property.Groups ?? []).Select(group => new WorkstationLocation(group.Id, group.Name ?? string.Empty)).ToList();
            errorMessage = string.Empty;
            return true;
        }
    }
}
