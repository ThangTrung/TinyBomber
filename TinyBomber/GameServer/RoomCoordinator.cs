using GameShared;

namespace GameServer;

internal enum RoomOperation { Create, Join, Leave }

// Directory, reservations and PendingOwner are accessed on the coordinator thread.
internal sealed class RoomCoordinator
{
    private readonly Dictionary<int, GameplayWorker> owners = new();
    private readonly int[] reservations;
    private readonly int finalPositionIdleMs;
    private int nextRoomId;
    internal GameplayWorker[] Workers { get; }
    internal ThreadManager Control { get; } = new();

    internal RoomCoordinator(int count, int finalPositionIdleMs)
    {
        Workers = Enumerable.Range(0, count).Select(id => new GameplayWorker(id)).ToArray();
        reservations = new int[count];
        this.finalPositionIdleMs = finalPositionIdleMs;
    }

    internal GameplayWorker? OwnerOf(int roomId) => owners.GetValueOrDefault(roomId);

    internal (int Id, GameplayWorker Worker) Reserve()
    {
        int index = Array.IndexOf(reservations, reservations.Min());
        int id = checked(++nextRoomId);
        reservations[index]++;
        owners.Add(id, Workers[index]);
        return (id, Workers[index]);
    }

    private void Forget(int roomId)
    {
        if (owners.Remove(roomId, out var worker)) reservations[worker.Id]--;
    }

    internal Task ChangeRoom(Client slot, Client.TCP connection, RoomOperation operation, int roomId)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Control.TryEnqueueControl(() =>
        {
            try { BeginChange(slot, connection, operation, roomId, completion); }
            catch (Exception error) { completion.TrySetException(error); throw; }
        }))
        {
            return Task.CompletedTask;
        }
        return completion.Task;
    }

    private void BeginChange(Client slot, Client.TCP connection, RoomOperation operation, int roomId,
        TaskCompletionSource completion)
    {
        if (slot.tcp != connection || connection.Retiring)
        {
            completion.SetResult();
            return;
        }
        var membership = connection.Membership;
        bool leave = operation == RoomOperation.Leave;
        RoomError? error = null;
        if (leave && membership?.RoomId != roomId) error = RoomError.RoomMismatch;
        else if (!leave && !slot.IsReady) error = RoomError.NotReady;
        else if (!leave && membership != null) error = RoomError.AlreadyInRoom;
        GameplayWorker? worker = null;
        if (error == null)
        {
            if (operation == RoomOperation.Create) (roomId, worker) = Reserve();
            else worker = OwnerOf(roomId);
            if (worker == null) error = RoomError.RoomNotFound;
        }
        if (error.HasValue)
        {
            ServerSend.RoomFailure(slot, error.Value);
            completion.SetResult();
            return;
        }

        var owner = worker!;
        connection.PendingOwner = owner;
        owner.Actions.EnqueueSystemAction(() =>
        {
            bool remove = false;
            try
            {
                if (connection.Retiring)
                    remove = operation == RoomOperation.Create;
                else if (leave)
                {
                    var room = slot.Room;
                    bool hadPlayer = slot.player != null;
                    remove = owner.Detach(slot);
                    room?.NotifyMemberLeft(slot.id, hadPlayer);
                    ServerSend.RoomChanged(slot, 0);
                }
                else
                {
                    EnterRoom(slot, connection, owner, roomId, operation == RoomOperation.Create);
                }
            }
            catch (Exception failure) { completion.TrySetException(failure); throw; }
            finally
            {
                Control.EnqueueSystemAction(() =>
                {
                    if (remove) Forget(roomId);
                    connection.PendingOwner = null;
                    completion.TrySetResult();
                });
            }
        });
    }

    private void EnterRoom(Client slot, Client.TCP connection, GameplayWorker owner, int roomId, bool create)
    {
        var room = owner.Find(roomId);
        if (create)
        {
            room = new GameLogic(roomId, finalPositionIdleMs);
            owner.Add(room);
        }
        // The last member may have left after the directory lookup.
        if (room == null) ServerSend.RoomFailure(slot, RoomError.RoomNotFound);
        else if (!room.TryAddMember(slot)) ServerSend.RoomFailure(slot, RoomError.RoomFull);
        else
        {
            connection.Membership = new RoomMembership(owner, room.Id);
            ServerSend.RoomChanged(slot, room.Id);
            ServerSend.MatchState(room);
        }
    }

    internal void Disconnect(Client slot, Client.TCP connection, Action releaseSlot,
        Action<GameLogic, int, bool>? notifyMemberLeft = null)
    {
        if (slot.tcp != connection || connection.Retiring) return;
        connection.Retiring = true;
        var owner = connection.PendingOwner ?? connection.Membership?.Worker;
        if (owner == null)
        {
            if (slot.Room != null || slot.player != null)
            {
                Console.Error.WriteLine($"[CLEANUP_FAILED] slot={slot.id} has room/player state without an owner; forcing slot release.");
                slot.Room = null;
                slot.player = null;
            }
            releaseSlot();
            return;
        }
        owner.Actions.EnqueueSystemAction(() =>
        {
            var room = slot.Room;
            int slotId = slot.id;
            bool hadPlayer = slot.player != null;
            bool empty;
            try { empty = owner.Detach(slot); }
            catch (Exception error)
            {
                connection.Membership = null;
                slot.Room = null;
                slot.player = null;
                Control.EnqueueSystemAction(() =>
                {
                    Console.Error.WriteLine(
                        $"[CLEANUP_FAILED] slot={slotId} worker={owner.Id} room={room?.Id} forcing slot release: {error}");
                    releaseSlot();
                });
                return;
            }
            // The acknowledgement depends only on completed ownership changes.

            Control.EnqueueSystemAction(() =>
            {
                if (empty) Forget(room!.Id);
                releaseSlot();
            });
            if (room != null)
            {
                if (notifyMemberLeft == null) room.NotifyMemberLeft(slotId, hadPlayer);
                else notifyMemberLeft(room, slotId, hadPlayer);
            }
        });
    }
}
