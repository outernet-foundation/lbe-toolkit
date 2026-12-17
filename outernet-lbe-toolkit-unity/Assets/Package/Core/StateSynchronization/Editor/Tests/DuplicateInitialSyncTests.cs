using System.Linq;
using FofX.Stateful;
using NUnit.Framework;

namespace Outernet.LBEToolkit.StateSynchronization.Tests
{
    public class DuplicateInitialSyncTests
    {
        private const string Topic = "duplicate";
        private const byte RequestInitialSyncEvent = 1;

        public class DuplicateState : StateObject
        {
            public StateValue<float> someValue { get; private set; }
        }

        private class Peer
        {
            public DuplicateState state;
            public StateSynchronizationTests.TestRealtimeClient client;
            public PeerToPeerStateSyncManager<DuplicateState> manager;
        }

        [Test]
        public void SecondInitialSyncReplyIsIgnored()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            Wire(new[] { host, joiner });

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            Assert.IsTrue(joiner.manager.synchronized);

            host.client.MockEventReceived(joiner.client.playerId, Topic, new byte[] { RequestInitialSyncEvent });

            Assert.IsTrue(joiner.manager.synchronized);

            joiner.state.someValue.value = 5f;
            host.state.someValue.value = 7f;
            host.manager.SendIncrementalSync();

            Assert.AreEqual(7f, joiner.state.someValue.value);
        }

        private static Peer CreatePeer(string name)
        {
            var peer = new Peer();
            peer.state = new DuplicateState();
            peer.state.Initialize(new ObserveThing.ObservationContext(), new DefaultLogger { logLevel = LogLevel.None }, name);
            peer.client = new StateSynchronizationTests.TestRealtimeClient();
            return peer;
        }

        private static PeerToPeerStateSyncManager<DuplicateState> CreateManager(Peer peer)
        {
            return new PeerToPeerStateSyncManager<DuplicateState>(peer.state, peer.client, Topic);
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
