using GameShared;
using Xunit;

namespace GameServer.Tests;

[Collection("Network metrics server state")]
public sealed class RoomLobbyTests
{
    [Fact]
    public void LobbyRequiresHandshakeAndRejectsMissingOrFullRooms()
    {
        var host = new Client(1) { Username = "Host" };
        TestHost.ChangeRoom(host, RoomOperation.Create);
        Assert.Null(host.Room);

        host.UdpConfirmed = true;
        TestHost.ChangeRoom(host, RoomOperation.Create);
        var room = Assert.IsType<GameLogic>(host.Room);
        var guests = Enumerable.Range(2, Constants.MAX_PLAYERS)
            .Select(id => new Client(id) { Username = $"Guest {id}", UdpConfirmed = true })
            .ToArray();

        try
        {
            TestHost.ChangeRoom(guests[0], RoomOperation.Join, 0);
            Assert.Null(guests[0].Room);
            for (int i = 0; i < guests.Length - 1; i++)
                TestHost.ChangeRoom(guests[i], RoomOperation.Join, room.Id);

            Assert.Equal(Constants.MAX_PLAYERS, room.Members.Count);
            TestHost.ChangeRoom(guests[^1], RoomOperation.Join, room.Id);
            Assert.Null(guests[^1].Room);
            TestHost.ChangeRoom(host, RoomOperation.Create);
            Assert.Same(room, host.Room);

            TestHost.ChangeRoom(host, RoomOperation.Leave, 0);
            Assert.Same(room, host.Room);
        }
        finally
        {
            foreach (var guest in guests) TestHost.Leave(guest);
            TestHost.Leave(host);
        }

        Assert.Null(TestHost.FindRoom(room.Id));
        TestHost.ChangeRoom(host, RoomOperation.Join, room.Id);
        Assert.Null(host.Room);
        Assert.True(host.IsReady);
    }

    [Fact]
    public void PlayerCanChangeRoomsAndOldPacketsCannotAffectRoundWithSameNumber()
    {
        var mover = new Client(1) { Username = "Mover", UdpConfirmed = true };
        var leftBehind = new Client(2) { Username = "Left", UdpConfirmed = true };
        var newHost = new Client(3) { Username = "Host", UdpConfirmed = true };
        var newGuest = new Client(4) { Username = "Guest", UdpConfirmed = true };

        try
        {
            TestHost.ChangeRoom(mover, RoomOperation.Create);
            GameLogic oldRoom = mover.Room!;
            TestHost.ChangeRoom(leftBehind, RoomOperation.Join, oldRoom.Id);
            oldRoom.StartRound(mover, oldRoom.Id, 0);
            int oldRoundId = oldRoom.RoundId;

            TestHost.ChangeRoom(newHost, RoomOperation.Create);
            GameLogic newRoom = newHost.Room!;
            TestHost.ChangeRoom(mover, RoomOperation.Leave, oldRoom.Id);
            TestHost.ChangeRoom(newGuest, RoomOperation.Join, newRoom.Id);
            TestHost.ChangeRoom(mover, RoomOperation.Join, newRoom.Id);
            newRoom.StartRound(newHost, newRoom.Id, 0, now: 0);

            Assert.Equal(MatchPhase.Playing, oldRoom.Phase);
            oldRoom.UpdateRound(long.MaxValue);
            Assert.Equal(leftBehind.id, oldRoom.WinnerId);
            Assert.Equal(oldRoundId, newRoom.RoundId);
            Player player = mover.player!;
            mover.tcp.SessionToken = ProtocolV2.NewSessionToken();
            var initial = (player.x, player.y);
            var (x, y) = (player.x + 0.0625f, player.y);
            ServerHandle.PlayerMovement(mover, oldRoom.Id, oldRoundId, x, y, moveSeq: 1, now: 0);
            newRoom.PlaceBomb(mover, oldRoom.Id, oldRoundId);
            Assert.Equal(initial, (player.x, player.y));
            newRoom.UpdateRound(long.MaxValue);
            Assert.True(player.isAlive);

            ServerHandle.PlayerMovement(mover, newRoom.Id, newRoom.RoundId, x, y, moveSeq: 1, now: 0);
            Assert.Equal((x, y), (player.x, player.y));
        }
        finally
        {
            foreach (var slot in new[] { mover, leftBehind, newHost, newGuest })
                TestHost.Leave(slot);
        }
    }
}
