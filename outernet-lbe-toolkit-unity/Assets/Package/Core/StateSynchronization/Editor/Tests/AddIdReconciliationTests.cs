using System.Collections.Generic;
using System.Linq;
using FofX.Stateful;
using NUnit.Framework;

namespace Outernet.LBEToolkit.StateSynchronization.Tests
{
    public class AddIdReconciliationTests
    {
        private const string Topic = "reconcile";
        private const byte HighFrequencyAddIdEvent = 5;

        public class ReconcileState : StateObject
        {
            public StateDictionary<int, ReconcilePlayerState> players { get; private set; }
        }

        public class ReconcilePlayerState : StateObject
        {
            public StateValue<float> someValue { get; private set; }
        }

        private class Peer
        {
            public ReconcileState state;
            public StateSynchronizationTests.TestRealtimeClient client;
            public PeerToPeerStateSyncManager<ReconcileState> manager;
        }

        [Test]
        public void DuplicateAddIdIsAppliedIdempotently()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            var addIds = new List<byte[]>();
            Wire(new[] { host, joiner }, addIds);

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            joiner.state.players.Add(2);
            joiner.manager.SendIncrementalSync();
            joiner.manager.AddHighFrequencyPrimitive("players/2/someValue", 255);

            Assert.IsNotEmpty(addIds);

            host.client.MockEventReceived(joiner.client.playerId, Topic, addIds[0]);

            joiner.state.players[2].someValue.value = 7f;
            joiner.manager.SendHighFrequencySync();

            Assert.AreEqual(7f, host.state.players[2].someValue.value);
        }

        [Test]
        public void LateJoinerReceivesRegistrationsViaReannounce()
        {
            var host = CreatePeer("host");
            var sender = CreatePeer("sender");
            var lateJoiner = CreatePeer("lateJoiner");
            Wire(new[] { host, sender, lateJoiner });

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            sender.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            sender.manager = CreateManager(sender);

            sender.state.players.Add(2);
            sender.manager.SendIncrementalSync();
            sender.manager.AddHighFrequencyPrimitive("players/2/someValue", 255);

            host.client.MockPlayerLeft(2);

            host.client.MockPlayerJoined(3);
            sender.client.MockPlayerJoined(3);
            lateJoiner.client.MockConnect(Topic, 3, 1, new[] { 1, 2, 3 });
            lateJoiner.manager = CreateManager(lateJoiner);

            Assert.IsTrue(lateJoiner.manager.synchronized);

            sender.state.players[2].someValue.value = 42f;
            sender.manager.SendHighFrequencySync();

            Assert.AreEqual(42f, lateJoiner.state.players[2].someValue.value);
            Assert.AreEqual(42f, host.state.players[2].someValue.value);
        }

        private static Peer CreatePeer(string name)
        {
            var peer = new Peer();
            peer.state = new ReconcileState();
            peer.state.Initialize(new ObserveThing.ObservationContext(), new DefaultLogger { logLevel = LogLevel.None }, name);
            peer.client = new StateSynchronizationTests.TestRealtimeClient();
            return peer;
        }

        private static PeerToPeerStateSyncManager<ReconcileState> CreateManager(Peer peer)
        {
            return new PeerToPeerStateSyncManager<ReconcileState>(peer.state, peer.client, Topic);
        }

        private static void Wire(Peer[] peers, List<byte[]> addIds = null)
        {
            foreach (var peer in peers)
            {
                var client = peer.client;
                peer.client.mockSendEvent = (data, reliable, targets, topic) =>
                {
                    if (addIds != null && data[0] == HighFrequencyAddIdEvent)
                        addIds.Add(data);

                    Deliver(peers, client, data, reliable, targets, topic);
                };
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
