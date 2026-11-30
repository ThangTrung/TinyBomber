using System.Diagnostics;

namespace GameServer;

internal sealed record RoomMembership(GameplayWorker Worker, int RoomId);

// Only the worker thread reads or changes this dictionary and the rooms in it.
internal sealed class GameplayWorker(int id)
{
    private readonly Dictionary<int, GameLogic> rooms = new();
    private readonly ThreadManager actions = new();
    private readonly ServerMetrics metrics = new(Stopwatch.GetTimestamp());
    private long requestedWindow;
    private int snapshotErrorReported;
    internal long PublishedWindow => Latest?.SampleId ?? 0;
    internal void RequestSnapshot(long window) => Volatile.Write(ref requestedWindow, window);

    private Thread? thread;
    private volatile bool running;

    internal int Id => id;
    internal int ThreadId => thread?.ManagedThreadId ?? 0;
    internal bool IsAlive => thread?.IsAlive == true;
    internal ThreadManager Actions => actions;
    internal ServerMetricsSnapshot? Latest => metrics.Latest;
    internal GameLogic? Find(int roomId)
    {
        RequireOwner();
        return rooms.GetValueOrDefault(roomId);
    }

    internal void Add(GameLogic room)
    {
        RequireOwner();
        rooms.Add(room.Id, room);
    }

    private void RequireOwner()
    {
        if (running && Thread.CurrentThread != thread)
            throw new InvalidOperationException($"Room state belongs to gameplay worker {Id}.");
    }

    internal bool Detach(Client slot)
    {
        RequireOwner();
        var membership = slot.tcp.Membership;
        if (slot.Room is not GameLogic room)
        {
            if (membership != null || slot.player != null)
                throw new InvalidOperationException($"Slot {slot.id} has state without a room.");
            return false;
        }
        if (membership?.Worker != this || membership.RoomId != room.Id ||
            (rooms.TryGetValue(room.Id, out var registered) && !ReferenceEquals(registered, room)))
            throw new InvalidOperationException($"Slot {slot.id} has inconsistent ownership for room {room.Id}.");
        room.RemoveMember(slot);
        slot.tcp.Membership = null;
        return room.Members.Count == 0 && rooms.Remove(room.Id);
    }

    internal void Start()
    {
        running = true;
        thread = new Thread(Run) { Name = $"GameplayWorker-{id}", IsBackground = true };
        thread.Start();
    }

    internal void Stop()
    {
        running = false;
        if (thread != null && !thread.Join(TimeSpan.FromSeconds(5)))
            throw new TimeoutException($"Worker {id} did not stop. Waiting actions: {actions.GetWaitingActionCount()}.");
        if (actions.GameplayRejected > 0)
            Console.WriteLine($"[WORKER_STOP] id={Id} peak={actions.GameplayPeak} rejected={actions.GameplayRejected}");
    }

    private void Run()
    {
        long deadline = Stopwatch.GetTimestamp() + TickPacer.Period;
        long lastRequest = 0;
        while (running)
        {
            metrics.BeginTick(Stopwatch.GetTimestamp());
            var batch = actions.DrainActions();
            long now = Stopwatch.GetTimestamp();
            foreach (var room in rooms.Values) room.UpdateRound(now);
            double workMs = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
            long request = Volatile.Read(ref requestedWindow);
            if (request != lastRequest)
            {
                lastRequest = request;
                long captureAt = Stopwatch.GetTimestamp();
                try
                {
                    var samples = rooms.Values.Select(RoomMetrics.Capture);
                    metrics.Publish(captureAt, DateTimeOffset.UtcNow, 0, 0, samples, actions.GetWaitingActionCount(),
                        captureAt, null, workerWindow: request, gameplayPeak: actions.GameplayPeak,
                        gameplayRejected: actions.GameplayRejected);
                    snapshotErrorReported = 0;
                }
                catch (Exception error)
                {
                    if (snapshotErrorReported++ == 0)
                        Console.Error.WriteLine($"[METRICS] Worker {id}: {error.Message}");
                }
            }
            metrics.EndGameplay(TickPacer.WaitUntil(deadline, batch), workMs);
            deadline = TickPacer.Next(deadline, Stopwatch.GetTimestamp());
        }
    }
}
