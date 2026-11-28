// Implements ISimObjects: AICreateSimulatedObject_EX1 spawns, AIRemoveObject removes, and the ObjectRemoved system event raises Removed.
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Sim.Native;

namespace NoticeToSimPilots.Sim;

public sealed class SimObjectSpawner : ISimObjects
{
    private static readonly TimeSpan SpawnTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RecentExceptionMemory = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RemovedByUsMemory = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AbandonedMemory = TimeSpan.FromMinutes(2);

    private sealed record PendingSpawn(string Title, string Key, TaskCompletionSource<uint> Done);
    private sealed record RecentException(uint Code, DateTime SeenUtc);

    private readonly SimConnectSession _session;
    private readonly object _gate = new();
    private readonly Dictionary<uint, PendingSpawn> _pendingByRequest = new();   // assigned-id request id -> spawn
    private readonly Dictionary<uint, uint> _requestBySendId = new();            // send id of our create call -> request id
    private readonly Dictionary<uint, RecentException> _recentExceptions = new(); // exceptions that arrived before the send id was stored
    private readonly Dictionary<uint, string> _objectKeys = new();               // objects we own: object id -> placement key
    private readonly ExpiringSet<uint> _removedByUs = new(RemovedByUsMemory);    // objects we removed; the sim's event may never come
    private readonly ExpiringSet<uint> _abandoned = new(AbandonedMemory);        // request ids whose spawn timed out or was cancelled
    private bool _subscribed;
    private uint _removedEventId;

    public SimObjectSpawner(SimConnectSession session)
    {
        _session = session;
        session.MessageReceived += OnMessage;
    }

    /// <summary>Raised on the dispatch thread when the sim removes an object we created (not when we removed it).</summary>
    public event Action<uint>? Removed;

    public async Task<uint> SpawnAsync(Placement placement, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureRemovedSubscription();

        uint requestId = _session.NextId();
        var pending = new PendingSpawn(placement.Title, placement.Key,
            new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            PurgeExpired();
            _pendingByRequest[requestId] = pending;
        }

        uint sendId = 0;
        bool succeeded = false;
        try
        {
            var init = new InitPosition(placement.Lat, placement.Lon, 0, 0, 0, placement.HeadingDeg, 1, 0);
            sendId = _session.Call(() => SimConnectNative.SimConnect_AICreateSimulatedObject_EX1(
                _session.Handle, placement.Title, "", init, requestId), $"AICreateSimulatedObject_EX1 '{placement.Title}'");

            lock (_gate)
            {
                // The rejection may have arrived before we knew the send id. Check the recent list now, under the same lock.
                if (_recentExceptions.Remove(sendId, out RecentException? early))
                    pending.Done.TrySetException(Rejected(placement.Title, early.Code));
                else
                    _requestBySendId[sendId] = requestId;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(SpawnTimeout);
            try
            {
                uint objectId = await pending.Done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                succeeded = true;
                return objectId;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new SimException(
                    $"Timed out after {SpawnTimeout.TotalSeconds:0} s waiting for the sim to create '{placement.Title}'.");
            }
        }
        finally
        {
            uint? lateObject = EndSpawn(requestId, sendId, pending, succeeded);
            if (lateObject is uint late) RemoveLate(late);
        }
    }

    public async Task RemoveAsync(uint objectId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            PurgeExpired();
            _objectKeys.Remove(objectId);
            _removedByUs.Add(objectId);
        }

        try
        {
            _session.Call(() => SimConnectNative.SimConnect_AIRemoveObject(_session.Handle, objectId, _session.NextId()),
                $"AIRemoveObject {objectId}");
        }
        catch
        {
            lock (_gate) _removedByUs.Remove(objectId);
            throw;
        }
        await Task.CompletedTask;
    }

    /// <summary>Drops stale entries from the purgeable sets. Call with _gate held.</summary>
    private void PurgeExpired()
    {
        _removedByUs.Purge();
        _abandoned.Purge();
    }

    /// <summary>
    /// Ends one spawn. If it did not succeed, its request id is remembered so a late ASSIGNED_OBJECT_ID is undone.
    /// Returns an object id to remove now when the create completed just as the caller gave up.
    /// </summary>
    private uint? EndSpawn(uint requestId, uint sendId, PendingSpawn pending, bool succeeded)
    {
        lock (_gate)
        {
            _pendingByRequest.Remove(requestId);
            if (sendId != 0) _requestBySendId.Remove(sendId);
            if (succeeded || pending.Done.Task.IsFaulted) return null;

            if (pending.Done.Task.IsCompletedSuccessfully)
            {
                uint late = pending.Done.Task.Result;
                _objectKeys.Remove(late);
                return late;
            }
            _abandoned.Add(requestId);
            return null;
        }
    }

    /// <summary>Removes an object created for a spawn nobody is waiting for. Failures are logged, not thrown.</summary>
    private void RemoveLate(uint objectId)
    {
        try
        {
            _session.Call(() => SimConnectNative.SimConnect_AIRemoveObject(_session.Handle, objectId, _session.NextId()),
                $"AIRemoveObject {objectId} (late)");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not remove object {objectId}, created after its spawn was abandoned: {ex.Message}");
        }
    }

    private void EnsureRemovedSubscription()
    {
        lock (_gate)
        {
            if (_subscribed) return;
            uint eventId = _session.NextId();
            _session.Call(() => SimConnectNative.SimConnect_SubscribeToSystemEvent(_session.Handle, eventId, "ObjectRemoved"),
                "SubscribeToSystemEvent ObjectRemoved");
            _removedEventId = eventId;
            _subscribed = true;
        }
    }

    private void OnMessage(uint recvId, byte[] message)
    {
        switch (recvId)
        {
            case SimMessages.RecvAssignedObjectId: OnAssignedObjectId(message); break;
            case SimMessages.RecvException: OnException(message); break;
            case SimMessages.RecvEventObjectAddRemove: OnAddRemove(message); break;
        }
    }

    private void OnAssignedObjectId(byte[] message)
    {
        if (message.Length < 20) return;
        var (requestId, objectId) = SimMessages.ParseAssignedObjectId(message);
        PendingSpawn? pending = null;
        bool lateAbandoned = false;
        lock (_gate)
        {
            if (_pendingByRequest.TryGetValue(requestId, out pending))
                _objectKeys[objectId] = pending.Key;
            else
                lateAbandoned = _abandoned.Remove(requestId);
        }

        if (pending != null)
        {
            pending.Done.TrySetResult(objectId);
            return;
        }
        if (lateAbandoned)
        {
            Log.Warn($"Object {objectId} was created after its spawn was abandoned; removing it.");
            RemoveLate(objectId);
        }
        else
        {
            Log.Warn($"Object {objectId} was created after its spawn request ended; it is not tracked.");
        }
    }

    private void OnException(byte[] message)
    {
        if (message.Length < 20) return;
        var (code, sendId) = SimMessages.ParseException(message);
        lock (_gate)
        {
            if (_requestBySendId.Remove(sendId, out uint requestId) && _pendingByRequest.TryGetValue(requestId, out var pending))
            {
                pending.Done.TrySetException(Rejected(pending.Title, code));
                return;
            }

            // Not one of ours yet (or not a spawn at all). Keep it briefly for the race above; old entries go.
            DateTime now = DateTime.UtcNow;
            _recentExceptions[sendId] = new RecentException(code, now);
            foreach (uint stale in _recentExceptions.Where(kv => now - kv.Value.SeenUtc > RecentExceptionMemory).Select(kv => kv.Key).ToList())
                _recentExceptions.Remove(stale);
        }
    }

    private void OnAddRemove(byte[] message)
    {
        if (message.Length < 24) return;
        var (eventId, objectId) = SimMessages.ParseObjectAddRemove(message);
        lock (_gate)
        {
            if (eventId != _removedEventId) return;
            if (_removedByUs.Remove(objectId)) return;
            if (!_objectKeys.Remove(objectId)) return;
        }
        Removed?.Invoke(objectId);
    }

    private static SimException Rejected(string title, uint code) =>
        new($"The sim rejected '{title}': {SimMessages.ExceptionName(code)} (code {code}).");
}

/// <summary>A set whose entries expire once they are older than maxAge. Not thread-safe: callers hold their own lock.</summary>
public sealed class ExpiringSet<T> where T : notnull
{
    private readonly Dictionary<T, DateTime> _added = new();
    private readonly TimeSpan _maxAge;
    private readonly Func<DateTime> _utcNow;

    public ExpiringSet(TimeSpan maxAge, Func<DateTime>? utcNow = null)
    {
        _maxAge = maxAge;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public int Count => _added.Count;

    /// <summary>Adds the item, or refreshes its timestamp if it is already present.</summary>
    public void Add(T item) => _added[item] = _utcNow();

    public bool Contains(T item) => _added.ContainsKey(item);

    /// <summary>Removes the item. Returns true when it was present, including when it has expired but not been purged yet.</summary>
    public bool Remove(T item) => _added.Remove(item);

    /// <summary>Drops every entry older than the maximum age. Returns how many were dropped.</summary>
    public int Purge()
    {
        DateTime now = _utcNow();
        List<T> stale = _added.Where(kv => now - kv.Value > _maxAge).Select(kv => kv.Key).ToList();
        foreach (T key in stale) _added.Remove(key);
        return stale.Count;
    }
}
