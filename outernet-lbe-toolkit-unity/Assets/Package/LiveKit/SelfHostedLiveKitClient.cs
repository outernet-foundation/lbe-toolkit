using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using LiveKit;
using LiveKit.Proto;
using UnityEngine;

namespace Outernet.LBEToolkit.StateSynchronization
{
    public class SelfHostedLiveKitClient : IRealtimeClient
    {
        private const string MintRoute = "/livekit-token/connection-details";

        public bool connected => (_room?.IsConnected ?? false) && _connectionComplete;
        public int playerId { get; private set; }
        public int hostId { get; private set; }

        public IEnumerable<int> players => _idToParticipant.Keys.Append(playerId);

        public event Action<int> onHostChanged;
        public event Action<int> onPlayerEnteredRoom;
        public event Action<int> onPlayerLeftRoom;
        public event Action<int, string, byte[]> onEventReceived;
        public event Action<string> onDisconnectedUnexpectedly;
        public event Action onJoinedRoom;
        public event Action onLeftRoom;

        private string _mintEndpointUrl;

        private Room _room;
        private Participant _host;
        private Dictionary<Participant, int> _participantToId = new Dictionary<Participant, int>();
        private Dictionary<int, Participant> _idToParticipant = new Dictionary<int, Participant>();
        private bool _connectionComplete;

        private readonly int MAX_MESSAGE_BYTES = 12000;
        private ushort nextFragmentedMessageId = 1;

        private Dictionary<(Participant sender, ushort id), FragmentedMessageData> _pendingFragmentedMessages =
            new Dictionary<(Participant sender, ushort id), FragmentedMessageData>();

        private class FragmentedMessageData
        {
            public Participant participant;
            public ushort id;
            public byte[][] fragments;
        }

        public SelfHostedLiveKitClient(string url)
        {
            _mintEndpointUrl = url.TrimEnd('/') + MintRoute;
        }

        private void HandleParticipantConnected(Participant participant)
        {
            if (participant != _room.LocalParticipant &&
                participant.Attributes.ContainsKey("completed-join") &&
                !_participantToId.ContainsKey(participant))
            {
                var id = int.Parse(participant.Attributes["id"]);
                _participantToId.Add(participant, id);
                _idToParticipant.Add(id, participant);
                onPlayerEnteredRoom?.Invoke(id);
            }
        }

        private void HandleParticipantAttributesChanged(Participant participant)
        {
            if (participant != _room.LocalParticipant &&
                participant.Attributes.ContainsKey("completed-join") &&
                !_participantToId.ContainsKey(participant))
            {
                var id = int.Parse(participant.Attributes["id"]);
                _participantToId.Add(participant, id);
                _idToParticipant.Add(id, participant);
                onPlayerEnteredRoom?.Invoke(id);
            }
        }

        private void HandleParticipantDiconnected(Participant participant)
        {
            if (!_participantToId.TryGetValue(participant, out var id))
                return;

            _participantToId.Remove(participant);
            _idToParticipant.Remove(id);

            onPlayerLeftRoom?.Invoke(id);

            if (!TryGetHost(out var newHost, out var newHostID))
                throw new Exception("No host found");

            if (newHostID == hostId)
                return;

            _host = newHost;
            hostId = newHostID;
            onHostChanged?.Invoke(hostId);
        }

        private void HandleDataReceived(byte[] data, Participant participant, DataPacketKind kind, string topic)
        {
            if (!_connectionComplete)
                return;

            var id = BitConverter.ToUInt16(data, 0);
            var fragmentIndex = BitConverter.ToUInt16(data, 2);
            var fragmentCount = BitConverter.ToUInt16(data, 4);
            var buffer = new byte[data.Length - 6];

            Buffer.BlockCopy(data, 6, buffer, 0, data.Length - 6);

            if (id == 0)
            {
                // this isn't a fragment, the other two values will also be zeros
                onEventReceived?.Invoke(_participantToId[participant], topic, buffer);
            }
            else
            {
                if (!_pendingFragmentedMessages.TryGetValue((participant, id), out var msg))
                {
                    msg = new FragmentedMessageData()
                    {
                        participant = participant,
                        id = id,
                        fragments = new byte[fragmentCount][]
                    };

                    _pendingFragmentedMessages.Add((participant, id), msg);
                }

                msg.fragments[fragmentIndex] = buffer;

                if (msg.fragments.All(x => x != null))
                {
                    _pendingFragmentedMessages.Remove((participant, id));
                    var fullMessage = msg.fragments.SelectMany(x => x).ToArray();
                    onEventReceived?.Invoke(_participantToId[participant], topic, fullMessage);
                }
            }
        }

        private void HandleDisconnected(Room room, DisconnectReason reason)
        {
            if (_room != room)
                return;

            _connectionComplete = false;
            playerId = 0;
            hostId = 0;

            _room.Dispose();
            _room = null;
            _participantToId.Clear();
            _idToParticipant.Clear();

            if (reason != DisconnectReason.ClientInitiated)
                onDisconnectedUnexpectedly?.Invoke(reason.ToString());

            onLeftRoom?.Invoke();
        }

        private bool TryGetHost(out Participant host, out int hostID)
        {
            if (_idToParticipant.Count == 0)
            {
                host = default;
                hostID = default;
                return false;
            }

            int foundID = int.MaxValue;
            Participant foundHost = default;

            foreach (var kvp in _idToParticipant)
            {
                if (kvp.Key < foundID)
                {
                    foundID = kvp.Key;
                    foundHost = kvp.Value;
                }
            }

            host = foundHost;
            hostID = foundID;
            return true;
        }

        public async UniTask Connect(string roomID, CancellationToken cancellationToken = default)
        {
            if (_room != null)
                throw new Exception("Already connected or connecting");

            _room = new Room();
            _room.ParticipantConnected += HandleParticipantConnected;
            _room.ParticipantAttributesChanged += HandleParticipantAttributesChanged;
            _room.ParticipantDisconnected += HandleParticipantDiconnected;
            _room.DataReceived += HandleDataReceived;
            _room.DisconnectedWithReason += HandleDisconnected;

            var tokenProvider = TokenSource.Endpoint(_mintEndpointUrl, null);

            Debug.Log("EP: CONNECTING AS " + SystemInfo.deviceUniqueIdentifier);

            var fetchConnectionDetailsTask = tokenProvider.FetchConnectionDetails(new()
            {
                RoomName = roomID,
                ParticipantIdentity = SystemInfo.deviceUniqueIdentifier,
                ParticipantName = SystemInfo.deviceUniqueIdentifier
            });

            await fetchConnectionDetailsTask;

            var connectionDetails = fetchConnectionDetailsTask.Result;

            var options = new LiveKit.RoomOptions();
            var connect = _room.Connect(connectionDetails.ServerUrl, connectionDetails.ParticipantToken, options);

            await UniTask.WaitUntil(() => _room.ConnectionState == ConnectionState.ConnConnected || connect.IsError, cancellationToken: cancellationToken);

            if (connect.IsError)
            {
                _connectionComplete = false;
                throw new Exception("Connection request failed.");
            }

            foreach (var participant in _room.RemoteParticipants.Values)
            {
                if (!participant.Attributes.ContainsKey("completed-join") ||
                    _participantToId.ContainsKey(participant))
                    continue;

                int id = int.Parse(participant.Attributes["id"]);

                _idToParticipant.Add(id, participant);
                _participantToId.Add(participant, id);
            }

            playerId = int.Parse(_room.LocalParticipant.Attributes["id"]);
            _idToParticipant.Add(playerId, _room.LocalParticipant);
            _participantToId.Add(_room.LocalParticipant, playerId);

            // There are no participants in the room yet, we're the host
            if (!TryGetHost(out var host, out var currentHostID))
                throw new Exception("No host found");

            _host = host;
            hostId = currentHostID;

            await _room.LocalParticipant.SetAttributes(new Dictionary<string, string>() { { "completed-join", "true" } });

            _connectionComplete = true;
            onJoinedRoom?.Invoke();
        }

        public UniTask Disconnect()
        {
            Debug.Log("EP: DISCONNECTING");
            _room?.Disconnect();
            return UniTask.CompletedTask;
        }

        public void SendEvent(byte[] data, bool reliable, int[] targets, string topic = null)
        {
            if (!connected)
                throw new Exception("Not connected");

            Debug.Log("EP: SENDING TO\n" + string.Join("\n", targets.Select(x => _idToParticipant[x].Identity).ToArray()));

            SendEventInternal(data, targets.Select(x => _idToParticipant[x].Identity).ToArray(), reliable, topic);
        }

        public void SendEvent(byte[] data, bool reliable, SyncTarget target, string topic = null)
        {
            if (!connected)
                throw new Exception("Not connected");

            string[] targets;

            switch (target)
            {
                case SyncTarget.All:
                    targets = _participantToId.Keys.Select(x => x.Identity).ToArray();
                    break;

                case SyncTarget.Others:
                    targets = _participantToId.Keys.Where(x => x.Identity != _room.LocalParticipant.Identity).Select(x => x.Identity).ToArray();
                    break;

                case SyncTarget.Server:
                    targets = new string[] { _host.Identity };
                    break;

                default:
                    throw new Exception($"Unhandled sync target {target}");
            }

            SendEventInternal(data, targets, reliable, topic);
        }

        private void SendEventInternal(byte[] data, string[] targets, bool reliable, string topic)
        {
            if (data.Length >= MAX_MESSAGE_BYTES)
            {
                //this message is too big, we'll have to fragment it
                var fragmentCount = Mathf.FloorToInt(data.Length / (float)MAX_MESSAGE_BYTES);
                var id = nextFragmentedMessageId;

                nextFragmentedMessageId = nextFragmentedMessageId == ushort.MaxValue ? (ushort)0 : (ushort)(nextFragmentedMessageId + 1);

                if (fragmentCount >= ushort.MaxValue)
                    throw new Exception($"Message too large. Message size is {data.Length}. Max size is 7864200000.");

                for (int i = 0; i < fragmentCount; i++)
                    _room.LocalParticipant.PublishData(FragmentAndAddHeader(id, (ushort)i, (ushort)fragmentCount, data, i * MAX_MESSAGE_BYTES, MAX_MESSAGE_BYTES), targets, reliable, topic);

                if (data.Length == fragmentCount * MAX_MESSAGE_BYTES)
                    return;

                _room.LocalParticipant.PublishData(FragmentAndAddHeader(id, (ushort)fragmentCount, (ushort)fragmentCount, data, fragmentCount * MAX_MESSAGE_BYTES, data.Length - (fragmentCount * MAX_MESSAGE_BYTES)), targets, reliable, topic);
            }
            else
            {
                _room.LocalParticipant.PublishData(FragmentAndAddHeader(0, 0, 0, data, 0, data.Length), targets, reliable, topic);
            }
        }

        private byte[] FragmentAndAddHeader(ushort id, ushort fragmentIndex, ushort fragmentCount, byte[] source, int offset, int length)
        {
            byte[] result = new byte[length + 6];
            result[0] = (byte)(id & 0xFF);
            result[1] = (byte)((id >> 8) & 0xFF);
            result[2] = (byte)(fragmentIndex & 0xFF);
            result[3] = (byte)((fragmentIndex >> 8) & 0xFF);
            result[4] = (byte)(fragmentCount & 0xFF);
            result[5] = (byte)((fragmentCount >> 8) & 0xFF);
            Buffer.BlockCopy(source, offset, result, 6, length);
            return result;
        }

        public void Dispose()
        {
            Debug.Log("EP: DISPOSING");
            _room?.Dispose();
            _room = null;
        }
    }
}