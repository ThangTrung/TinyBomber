using System.Net;
using GameShared;
using Peer = GameServer.Tests.HandshakeDeadlineTests.Peer;

namespace GameServer.Tests;

[Collection("Network metrics server state")]
public sealed class RoomWorkerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task PipelinedHandoffsRunOnRoomOwnersAndShutdownJoinsEveryWorker(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var ports = Server.Start(3, IPAddress.Loopback, 0, 0, count);
        var workers = Server.Rooms.Workers;
        var peers = new List<Peer>();
        try
        {
            for (int i = 0; i < 3; ++i)
            {
                var peer = await Peer.OpenAsync(ports.TcpPort, token);
                peers.Add(peer);
                await peer.CompleteHandshakeAsync(ports.UdpPort, token);
            }

            Assert.Throws<InvalidOperationException>(() => workers[0].Find(1));
            int first = await Create(peers[0]);
            int second = await Create(peers[1]);
            var traveller = peers[2];
            await traveller.Stream.WriteAsync(JoinAndStart(first), token);
            await ReadJoinedRound(first);
            var oldSnapshot = await SnapshotWith(first, MatchPhase.Playing, second, MatchPhase.Waiting);
            var firstThread = await GameplayThread(peers[0]);
            Assert.Equal(firstThread, await GameplayThread(traveller));

            byte[] leave = HandshakeDeadlineTests.ClientFrame(ClientPackets.leaveRoom, p => p.Write(first));
            await traveller.Stream.WriteAsync(leave.Concat(JoinAndStart(second)).ToArray(), token);
            using (var left = await traveller.ReadAsync(ServerPackets.roomChanged, token))
                Assert.Equal(0, left.ReadInt());
            await ReadJoinedRound(second);
            int secondThread = await GameplayThread(peers[1]);
            Assert.Equal(secondThread, await GameplayThread(traveller));
            Assert.Equal(count == 1, firstThread == secondThread);

            var after = await SnapshotWith(first, MatchPhase.Finished, second, MatchPhase.Playing);
            Assert.Equal(count, after.Workers.Count);
            Assert.Equal(2, after.Workers.Sum(w => w.Rooms));
            Assert.Equal(2, oldSnapshot.Rooms.Single(r => r.Id == first).Members);
            Assert.Equal(1, after.Rooms.Single(r => r.Id == first).Members);
            Assert.Equal(MatchPhase.Waiting, oldSnapshot.Rooms.Single(r => r.Id == second).Phase);
            Assert.Equal(workers[0].ThreadId, firstThread);
            Assert.Equal(workers[count == 1 ? 0 : 1].ThreadId, secondThread);

            async Task ReadJoinedRound(int id)
            {
                using (var joined = await traveller.ReadAsync(ServerPackets.roomChanged, token))
                    Assert.Equal(id, joined.ReadInt());
                using (var round = await traveller.ReadAsync(ServerPackets.roundBegin, token, skipMatchState: true))
                    Assert.Equal((id, 1, 2), (round.ReadInt(), round.ReadInt(), round.ReadInt()));
                foreach (var kind in new[] { ServerPackets.mapData, ServerPackets.spawnPlayer,
                         ServerPackets.spawnPlayer, ServerPackets.matchState })
                    using (var frame = await traveller.ReadAsync(kind, token)) Assert.Equal(id, frame.ReadInt());
            }
        }
        finally
        {
            // Stop with live connections in two rooms.
            try { Server.Shutdown(); }
            finally { foreach (var peer in peers) peer.Dispose(); }
        }
        Assert.All(workers, w => Assert.False(w.IsAlive));
        Assert.All(Server.clients.Values, slot =>
        {
            Assert.Null(slot.tcp.socket);
            Assert.Null(slot.Room);
            Assert.Null(slot.player);
        });

        async Task<int> Create(Peer peer)
        {
            await peer.SendAsync(ClientPackets.createRoom, token);
            using var changed = await peer.ReadAsync(ServerPackets.roomChanged, token);
            return changed.ReadInt();
        }

        async Task<int> GameplayThread(Peer peer)
        {
            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slot = Server.clients[peer.SlotId];
            slot.tcp.EnqueueGameplay(slot, slot.tcp.Membership, _ => result.SetResult(Environment.CurrentManagedThreadId));
            return await result.Task.WaitAsync(token);
        }

        async Task<ServerMetricsSnapshot> SnapshotWith(int a, MatchPhase phaseA, int b, MatchPhase phaseB)
        {
            while (true)
            {
                var sample = Server.LatestMetrics;
                if (sample != null && sample.Rooms.Any(r => r.Id == a && r.Phase == phaseA) &&
                    sample.Rooms.Any(r => r.Id == b && r.Phase == phaseB)) return sample;
                await Task.Delay(20, token);
            }
        }
    }

    private static byte[] JoinAndStart(int id)
    {
        var join = HandshakeDeadlineTests.ClientFrame(ClientPackets.joinRoom, p => p.Write(id));
        var start = HandshakeDeadlineTests.ClientFrame(ClientPackets.requestStart, p => { p.Write(id); p.Write(0); });
        return join.Concat(start).ToArray();
    }

    [Fact]
    public void RejoiningTheSameRoomInvalidatesDelayedWorkFromPriorMembership()
    {
        var coordinator = new RoomCoordinator(1, 200);
        var owner = coordinator.Workers[0];
        var host = new Client(1) { UdpConfirmed = true, Username = "host" };
        var guest = new Client(2) { UdpConfirmed = true, Username = "guest" };
        Change(host, RoomOperation.Create, 0);
        var room = host.Room!;
        Change(guest, RoomOperation.Join, room.Id);
        var previous = guest.tcp.Membership;
        Change(guest, RoomOperation.Leave, room.Id);
        Change(guest, RoomOperation.Join, room.Id);

        var applied = new List<string>();
        guest.tcp.EnqueueGameplay(guest, previous, _ => applied.Add("old"));
        guest.tcp.EnqueueGameplay(guest, guest.tcp.Membership, _ => applied.Add("current"));
        Assert.Equal(2, owner.Actions.DrainActions().Succeeded);
        Assert.Equal(new[] { "current" }, applied);

        void Change(Client slot, RoomOperation operation, int id)
        {
            var done = coordinator.ChangeRoom(slot, slot.tcp, operation, id);
            coordinator.Control.DrainActions();
            owner.Actions.DrainActions();
            coordinator.Control.DrainActions();
            Assert.True(done.IsCompletedSuccessfully);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisconnectCleanupAcknowledgesStateIndependentlyOfNotification(bool corruptOwnership)
    {
        var coordinator = new RoomCoordinator(1, 200);
        var worker = coordinator.Workers[0];
        var slot = new Client(1) { Username = "first", UdpConfirmed = true };
        var old = slot.tcp;
        void CreateRoom()
        {
            var done = coordinator.ChangeRoom(slot, slot.tcp, RoomOperation.Create, 0);
            coordinator.Control.DrainActions();
            worker.Actions.DrainActions();
            coordinator.Control.DrainActions();
            Assert.True(done.IsCompletedSuccessfully);
        }

        CreateRoom();
        var room = slot.Room!;
        slot.player = new Player(slot.id, "first", 0, 0);
        if (corruptOwnership) old.Membership = new RoomMembership(worker, room.Id + 1);
        bool notificationAttempted = false;
        bool detachedBeforeNotification = false;
        coordinator.Disconnect(slot, old, () => slot.tcp = new Client.TCP(slot.id), (_, _, _) =>
        {
            notificationAttempted = true;
            detachedBeforeNotification = slot.Room == null && slot.player == null && old.Membership == null &&
                room.Members.Count == 0 && worker.Find(room.Id) == null;
            throw new IOException("Injected departure notification failure");
        });
        var batch = worker.Actions.DrainActions();
        Assert.Same(old, slot.tcp);
        Assert.True(old.Retiring);
        Assert.Equal(1, coordinator.Control.GetWaitingActionCount());
        coordinator.Control.DrainActions();

        if (corruptOwnership)
        {
            Assert.False(notificationAttempted);
            Assert.Same(old, slot.tcp);
            Assert.Same(room, slot.Room);
            Assert.Contains(slot, room.Members);
            Assert.Same(worker, coordinator.OwnerOf(room.Id));
            return;
        }

        Assert.True(notificationAttempted);
        Assert.True(detachedBeforeNotification);
        Assert.Equal(1, batch.Failed);
        Assert.Null(old.Membership);
        Assert.Null(slot.Room);
        Assert.Null(slot.player);
        Assert.Empty(room.Members);
        Assert.Null(worker.Find(room.Id));
        Assert.Null(coordinator.OwnerOf(room.Id));
        Assert.NotSame(old, slot.tcp);
        CreateRoom();
        Assert.NotEqual(room.Id, slot.Room!.Id);
    }

    [Fact]
    public void ReservationsAndCleanupAreOrderedAcrossOwnerQueues()
    {
        var coordinator = new RoomCoordinator(2, 200);
        var slots = Enumerable.Range(1, 3).Select(id => new Client(id) { UdpConfirmed = true, Username = "test" }).ToArray();
        var requests = slots.Select(slot => coordinator.ChangeRoom(slot, slot.tcp, RoomOperation.Create, 0)).ToArray();
        coordinator.Control.DrainActions();
        var first = coordinator.Workers[0];
        var second = coordinator.Workers[1];
        Assert.Equal(2, first.Actions.GetWaitingActionCount());
        Assert.Equal(1, second.Actions.GetWaitingActionCount());

        // Keep worker 0 paused while worker 1 creates its room and finishes its handoff.
        second.Actions.DrainActions();
        coordinator.Control.DrainActions();
        Assert.True(requests[1].IsCompletedSuccessfully);
        Assert.False(requests[0].IsCompleted);
        var old = slots[0].tcp;
        bool released = false;
        coordinator.Disconnect(slots[0], old, () => { slots[0].tcp = new Client.TCP(1); released = true; });
        Assert.True(old.Retiring);
        first.Actions.DrainActions();
        Assert.False(released);
        Assert.Same(old, slots[0].tcp);
        coordinator.Control.DrainActions();
        Assert.True(released);
        Assert.Null(slots[0].Room);
        Assert.Null(coordinator.OwnerOf(1));
        Assert.NotNull(slots[1].Room);
        Assert.NotNull(slots[2].Room);
    }
}
