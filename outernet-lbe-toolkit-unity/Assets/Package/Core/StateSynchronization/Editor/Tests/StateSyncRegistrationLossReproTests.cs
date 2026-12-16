using System;
using System.Linq;
using FofX.Stateful;
using NUnit.Framework;

namespace Outernet.LBEToolkit.StateSynchronization.Tests
{
    public class StateSyncRegistrationLossReproTests
    {
        private const string Topic = "repro";

        public class ReproState : StateObject
        {
            public StateValue<float> someValue { get; private set; }
        }

        private class Peer
        {
            public ReproState state;
            public StateSynchronizationTests.TestRealtimeClient client;
            public PeerToPeerStateSyncManager<ReproState> manager;
        }

        [Test]
        public void Baseline_HighFrequencySyncAppliesValueToOtherClient()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            var peers = new[] { host, joiner };
            Wire(peers);

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            Assert.IsTrue(joiner.manager.synchronized, "joiner must complete initial sync before the repro perturbation");

            host.manager.AddHighFrequencyPrimitive("someValue", 16);
            host.state.someValue.value = 7f;
            host.manager.SendHighFrequencySync();

            Assert.AreEqual(7f, joiner.state.someValue.value);
        }

        [Test]
        public void Repro1_HighFrequencyPrimitiveAddedWhileDisconnectedSyncsAfterReconnect()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            var peers = new[] { host, joiner };
            Wire(peers);

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            host.client.Disconnect();

            var thrown = Assert.Throws<Exception>(() => host.manager.AddHighFrequencyPrimitive("someValue", 16));
            Assert.AreEqual("Not connected", thrown.Message);

            host.client.MockConnect(Topic, 1, 1, new[] { 1, 2 });

            host.manager.AddHighFrequencyPrimitive("someValue", 16);
            host.state.someValue.value = 42f;
            host.manager.SendHighFrequencySync();

            Assert.AreEqual(42f, joiner.state.someValue.value);
        }

        [Test]
        public void Repro2_PlayerIdChangesAfterUnexpectedDisconnectSyncsToOtherClient()
        {
            var host = CreatePeer("host");
            var joiner = CreatePeer("joiner");
            var peers = new[] { host, joiner };
            Wire(peers);

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            joiner.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });

            host.manager = CreateManager(host);
            joiner.manager = CreateManager(joiner);

            joiner.manager.AddHighFrequencyPrimitive("someValue", 16);

            joiner.client.Disconnect();
            host.client.MockPlayerLeft(2);

            joiner.client.MockConnect(Topic, 3, 1, new[] { 1, 3 });
            host.client.MockPlayerJoined(3);

            joiner.state.someValue.value = 42f;
            joiner.manager.SendHighFrequencySync();

            Assert.AreEqual(42f, host.state.someValue.value);
        }

        [Test]
        public void Repro3_ManagerAwaitingInitialSyncThatBecomesHostSynchronizes()
        {
            var host = CreatePeer("host");
            var awaiting = CreatePeer("awaiting");
            var sender = CreatePeer("sender");
            var peers = new[] { host, awaiting, sender };
            Wire(peers);

            host.client.MockConnect(Topic, 1, 1, new[] { 1 });
            host.client.MockPlayerJoined(2);
            host.client.MockPlayerJoined(3);
            awaiting.client.MockConnect(Topic, 2, 1, new[] { 1, 2 });
            sender.client.MockConnect(Topic, 3, 1, new[] { 1, 2, 3 });

            awaiting.manager = CreateManager(awaiting);
            sender.manager = CreateManager(sender);

            sender.manager.AddHighFrequencyPrimitive("someValue", 16);

            awaiting.client.MockHostChanged(2);
            sender.client.MockHostChanged(2);

            Assert.IsTrue(awaiting.manager.synchronized, "a manager that becomes host must be synchronized, matching the constructor host path");

            sender.state.someValue.value = 42f;
            sender.manager.SendHighFrequencySync();

            Assert.AreEqual(42f, awaiting.state.someValue.value);
        }

        private static Peer CreatePeer(string name)
        {
            var peer = new Peer();
            peer.state = new ReproState();
            peer.state.Initialize(new ObserveThing.ObservationContext(), new DefaultLogger { logLevel = LogLevel.None }, name);
            peer.client = new StateSynchronizationTests.TestRealtimeClient();
            return peer;
        }

        private static PeerToPeerStateSyncManager<ReproState> CreateManager(Peer peer)
        {
            return new PeerToPeerStateSyncManager<ReproState>(peer.state, peer.client, Topic);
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
