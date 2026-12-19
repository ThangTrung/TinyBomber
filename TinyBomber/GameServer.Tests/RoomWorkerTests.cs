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

    [Fact]
    public void FullWorkerKeepsLifecycleFifoAndAllowsDroppedUdpSequenceToRetry()
    {
        var coordinator = new RoomCoordinator(2, 200);
        var worker = coordinator.Workers[0];
        var slot = new Client(1) { Username = "a", UdpConfirmed = true };
        var create = coordinator.ChangeRoom(slot, slot.tcp, RoomOperation.Create, 0);
        coordinator.Control.DrainActions();
        worker.Actions.DrainActions();
        coordinator.Control.DrainActions();
        Assert.True(create.IsCompletedSuccessfully);
        var route = slot.tcp.Membership!;
        int applied = 0;
        for (int i = 0; i < ThreadManager.GameplayLimit; i++)
            slot.tcp.EnqueueGameplay(slot, route, _ =>
            {
                if (applied++ == 0)
                    slot.tcp.EnqueueGameplay(slot, route, _ => applied = -10000, udp: true);
            });
        slot.tcp.EnqueueGameplay(slot, route, _ => applied = -10000, udp: true);
        Assert.False(slot.tcp.Closing);
        Assert.True(coordinator.Workers[1].Actions.TryEnqueueGameplay(() => { }));
        Assert.Equal(1, coordinator.Workers[1].Actions.DrainActions().Succeeded);
        worker.Actions.DrainActions();
        Assert.Equal(ThreadManager.GameplayLimit, applied);
        Assert.Equal(2, worker.Actions.GameplayRejected);
        slot.tcp.EnqueueGameplay(slot, route, _ => applied++);
        for (int i = 1; i < ThreadManager.GameplayLimit; i++) worker.Actions.TryEnqueueGameplay(() => { });
        var leave = coordinator.ChangeRoom(slot, slot.tcp, RoomOperation.Leave, route.RoomId);
        coordinator.Control.DrainActions();
        worker.Actions.DrainActions();
        coordinator.Control.DrainActions();
        Assert.True(leave.IsCompletedSuccessfully);
        Assert.Null(slot.Room);
        Assert.Equal(ThreadManager.GameplayLimit + 1, applied);
        Assert.Equal(ThreadManager.GameplayLimit, worker.Actions.GameplayPeak);
    }

    [Fact]
    public async Task ReliableOverloadRetiresOneSessionAndShutdownWaitsForFullOwner()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var resume = new ManualResetEventSlim();
        var token = timeout.Token;
        var ports = Server.Start(1, IPAddress.Loopback, 0, 0, 2);
        var workers = Server.Rooms.Workers;
        Task? shutdown = null;
        try
        {
            using var peer = await Peer.OpenAsync(ports.TcpPort, token);
            await peer.CompleteHandshakeAsync(ports.UdpPort, token);
            await peer.SendAsync(ClientPackets.createRoom, token);
            using var room = await peer.ReadAsync(ServerPackets.roomChanged, token);
            int id = room.ReadInt();
            var slot = Server.clients[peer.SlotId];
            var old = slot.tcp;
            var owner = old.Membership!.Worker;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(owner.Actions.TryEnqueueGameplay(() =>
            {
                entered.SetResult();
                resume.Wait(token);
            }));
            await entered.Task.WaitAsync(token);
            for (int i = 1; i < ThreadManager.GameplayLimit; i++)
                Assert.True(owner.Actions.TryEnqueueGameplay(() => { }));

            var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workers.Single(w => w != owner).Actions.EnqueueAction(() => advanced.SetResult());
            await advanced.Task.WaitAsync(token);
            await peer.SendAsync(ClientPackets.requestStart, token, p => { p.Write(id); p.Write(0); });
            while (!old.Retiring) await Task.Delay(5, token);
            Assert.Same(old, slot.tcp);
            Assert.NotNull(old.Membership);
            shutdown = Task.Run(Server.Shutdown);
            while (!Server.WriteContext(slot.id, old).Stopping) await Task.Delay(5, token);
            Assert.False(shutdown.IsCompleted);
            resume.Set();
            await shutdown.WaitAsync(token);
            Assert.NotSame(old, slot.tcp);
            Assert.Null(slot.player);
            Assert.Null(slot.Room);
            Assert.Null(old.Membership);
            Assert.Null(Server.Rooms.OwnerOf(id));
            Assert.All(workers, w => Assert.False(w.IsAlive));
            Assert.Equal(1, owner.Actions.GameplayRejected);
        }
        finally
        {
            resume.Set();
            if (shutdown == null) Server.Shutdown();
            else await shutdown;
        }
    }

    private static byte[] JoinAndStart(int id)
    {
        var join = HandshakeDeadlineTests.ClientFrame(ClientPackets.joinRoom, p => p.Write(id));
        var start = HandshakeDeadlineTests.ClientFrame(ClientPackets.requestStart, p => { p.Write(id); p.Write(0); });
        return join.Concat(start).ToArray();
    }

    [Fact]
    public async Task ConcurrentJoinsToOneRoomRespectCapacityAndMembership()
    {
        var rooms = new RoomCoordinator(2, 200);
        var owner = rooms.Workers[0];
        void Pump()
        {
            rooms.Control.DrainActions();
            owner.Actions.DrainActions();
            rooms.Control.DrainActions();
        }
        var host = new Client(1) { Username = "host", UdpConfirmed = true };
        var create = rooms.ChangeRoom(host, host.tcp, RoomOperation.Create, 0);
        Pump();
        await create;
        var room = host.Room!;
        var guests = Enumerable.Range(2, 2 * Constants.MAX_PLAYERS)
            .Select(id => new Client(id) { Username = $"guest{id}", UdpConfirmed = true }).ToArray();
        // Submit all handoffs before the owner makes any admission decision.
        var joins = guests.Select(guest => rooms.ChangeRoom(guest, guest.tcp, RoomOperation.Join, room.Id)).ToArray();
        Pump();
        Assert.All(joins, join => Assert.True(join.IsCompletedSuccessfully));
        Assert.Equal(Constants.MAX_PLAYERS, room.Members.Count);
        Assert.Contains(host, room.Members);
        foreach (var slot in guests)
        {
            Assert.Equal(room.Members.Contains(slot), slot.Room == room);
            Assert.Equal(slot.Room?.Id, slot.tcp.Membership?.RoomId);
            Assert.Null(slot.tcp.PendingOwner);
        }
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
            Assert.NotSame(old, slot.tcp);
            Assert.Null(old.Membership);
            Assert.Null(slot.Room);
            Assert.Null(slot.player);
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
