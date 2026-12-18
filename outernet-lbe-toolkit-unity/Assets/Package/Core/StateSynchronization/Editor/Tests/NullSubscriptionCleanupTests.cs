using System.Linq;
using FofX.Stateful;
using NUnit.Framework;

namespace Outernet.LBEToolkit.StateSynchronization.Tests
{
    public class NullSubscriptionCleanupTests
    {
        private const string Topic = "cleanup";

        public class CleanupState : StateObject
        {
            public StateDictionary<int, CleanupPlayerState> players { get; private set; }
        }

        public class CleanupPlayerState : StateObject
        {
            public StateValue<float> someValue { get; private set; }
        }

        private class Peer
        {
            public CleanupState state;
            public StateSynchronizationTests.TestRealtimeClient client;
            public PeerToPeerStateSyncManager<CleanupState> manager;
        }

        [Test]
        public void PlayerLeftWithUnresolvedEntryDoesNotThrow()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            Wire(new[] { host, joiner });

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            joiner.state.players.Add(2);
            joiner.manager.AddHighFrequencyPrimitive("players/2/someValue", 16);

            host.client.MockPlayerLeft(2);

            Assert.Pass();
        }

        [Test]
        public void DisposeWithUnresolvedEntryDoesNotThrow()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            Wire(new[] { host, joiner });

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            joiner.state.players.Add(2);
            joiner.manager.AddHighFrequencyPrimitive("players/2/someValue", 16);

            host.manager.Dispose();

            Assert.Pass();
        }

        private static Peer CreatePeer(string name)
        {
            var peer = new Peer();
            peer.state = new CleanupState();
            peer.state.Initialize(new ObserveThing.ObservationContext(), new DefaultLogger { logLevel = LogLevel.None }, name);
            peer.client = new StateSynchronizationTests.TestRealtimeClient();
            return peer;
        }

        private static PeerToPeerStateSyncManager<CleanupState> CreateManager(Peer peer)
        {
            return new PeerToPeerStateSyncManager<CleanupState>(peer.state, peer.client, Topic);
        }

        private static void Wire(Peer[] peers)
        {
            foreach (var peer in peers)
            {
                var client = peer.client;
                peer.client.mockSendEvent = (data, reliable, targets, topic) => Deliver(peers, client, data, reliable, targets, topic);
            }
        }

        private static void Deliver(
            Peer[] peers,
            StateSynchronizationTests.TestRealtimeClient sender,
            byte[] data,
            bool reliable,
            int[] targets,
            string topic
        )
        {
            foreach (var peer in peers)
            {
                if (peer.client == sender)
                    continue;

                if (!targets.Contains(peer.client.playerId))
                    continue;

                peer.client.MockEventReceived(sender.playerId, topic, data);
            }
        }
    }
}
