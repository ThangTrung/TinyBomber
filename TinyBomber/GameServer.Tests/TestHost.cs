namespace GameServer.Tests;

// Deterministic single-consumer pump for socket fixtures that control their own round clock.
internal static class TestHost
{
    internal static int Waiting => Server.Rooms.Control.GetWaitingActionCount() +
        Server.Rooms.Workers.Sum(w => w.Actions.GetWaitingActionCount());
    internal static int LastFailed { get; private set; }

    internal static void Pump()
    {
        LastFailed = 0;
        do
        {
            LastFailed += Server.Rooms.Control.DrainActions().Failed;
            foreach (var worker in Server.Rooms.Workers)
                LastFailed += worker.Actions.DrainActions().Failed;
        } while (Waiting > 0);
        Assert.Equal(0, LastFailed);
    }

    internal static GameLogic CreateRoom()
    {
        var (id, owner) = Server.Rooms.Reserve();
        var room = new GameLogic(id);
        owner.Add(room);
        return room;
    }

    internal static GameLogic? FindRoom(int id) => Server.Rooms.OwnerOf(id)?.Find(id);

    internal static void Bind(Client slot, GameLogic room)
    {
        var worker = Server.Rooms.OwnerOf(room.Id) ?? Server.Rooms.Workers[0];
        slot.tcp.Membership = new RoomMembership(worker, room.Id);
    }

    internal static void ChangeRoom(Client slot, RoomOperation op, int id = 0)
    {
        var completion = Server.Rooms.ChangeRoom(slot, slot.tcp, op, id);
        Pump();
        completion.GetAwaiter().GetResult();
    }

    internal static void Leave(Client slot)
    {
        if (slot.Room is { } room) ChangeRoom(slot, RoomOperation.Leave, room.Id);
    }

    internal static void Disconnect(int id, Client.TCP connection)
    {
        Server.Disconnect(id, connection);
        if (Server.clients.TryGetValue(id, out var slot) && slot.tcp == connection) Pump();
    }
}
