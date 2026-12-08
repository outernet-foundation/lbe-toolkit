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
        private string _host;
        private Dictionary<string, int> _participantToId = new Dictionary<string, int>();
        private Dictionary<int, string> _idToParticipant = new Dictionary<int, string>();
        private bool _connectionComplete;

        private readonly int MAX_MESSAGE_BYTES = 12000;

        public SelfHostedLiveKitClient(string url)
        {
            _mintEndpointUrl = url.TrimEnd('/') + MintRoute;
        }

        private void HandleParticipantConnected(Participant participant)
        {
            if (participant != _room.LocalParticipant &&
                participant.Attributes.ContainsKey("completed-join") &&
                !_participantToId.ContainsKey(participant.Identity))
            {
                var id = int.Parse(participant.Attributes["id"]);
                _participantToId.Add(participant.Identity, id);
                _idToParticipant.Add(id, participant.Identity);
                onPlayerEnteredRoom?.Invoke(id);
            }
        }

        private void HandleParticipantAttributesChanged(Participant participant)
        {
            if (participant != _room.LocalParticipant &&
                participant.Attributes.ContainsKey("completed-join") &&
                !_participantToId.ContainsKey(participant.Identity))
            {
                var id = int.Parse(participant.Attributes["id"]);
                _participantToId.Add(participant.Identity, id);
                _idToParticipant.Add(id, participant.Identity);
                onPlayerEnteredRoom?.Invoke(id);
            }
        }

        private void HandleParticipantDiconnected(Participant participant)
        {
            if (!_participantToId.TryGetValue(participant.Identity, out var id))
                return;

            _participantToId.Remove(participant.Identity);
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

            onEventReceived?.Invoke(_participantToId[participant.Identity], topic, data);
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

        private bool TryGetHost(out string host, out int hostID)
        {
            if (_idToParticipant.Count == 0)
            {
                host = default;
                hostID = default;
                return false;
            }

            int foundID = int.MaxValue;
            string foundHost = default;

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
            _room.RegisterByteStreamHandler("large-events", HandleByteStream);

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
                    _participantToId.ContainsKey(participant.Identity))
                    continue;

                int id = int.Parse(participant.Attributes["id"]);

                _idToParticipant.Add(id, participant.Identity);
                _participantToId.Add(participant.Identity, id);
            }

            playerId = int.Parse(_room.LocalParticipant.Attributes["id"]);
            _idToParticipant.Add(playerId, _room.LocalParticipant.Identity);
            _participantToId.Add(_room.LocalParticipant.Identity, playerId);

            // There are no participants in the room yet, we're the host
            if (!TryGetHost(out var host, out var currentHostID))
                throw new Exception("No host found");

            _host = host;
            hostId = currentHostID;

            await _room.LocalParticipant.SetAttributes(new Dictionary<string, string>() { { "completed-join", "true" } });

            _connectionComplete = true;
            onJoinedRoom?.Invoke();
        }

        private void HandleByteStream(ByteStreamReader reader, string identity)
            => HandleByteStreamTask(reader, identity).Forget();

        private async UniTask HandleByteStreamTask(ByteStreamReader reader, string identity)
        {
            var readInstruction = reader.ReadAll();
            await readInstruction;

            if (!connected)
                return;

            var customTopic = reader.Info.Attributes["custom-topic"];
            onEventReceived?.Invoke(_participantToId[identity], customTopic, readInstruction.Bytes);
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

            Debug.Log("EP: SENDING TO\n" + string.Join("\n", targets.Select(x => _idToParticipant[x]).ToArray()));

            SendEventInternal(data, targets.Select(x => _idToParticipant[x]).ToArray(), reliable, topic);
        }

        public void SendEvent(byte[] data, bool reliable, SyncTarget target, string topic = null)
        {
            if (!connected)
                throw new Exception("Not connected");

            string[] targets;

            switch (target)
            {
                case SyncTarget.All:
                    targets = _participantToId.Keys.ToArray();
                    break;

                case SyncTarget.Others:
                    targets = _participantToId.Keys.Where(x => x != _room.LocalParticipant.Identity).ToArray();
                    break;

                case SyncTarget.Server:
                    targets = new string[] { _host };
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
                SendEventAsFile(data, targets, topic).Forget();
            }
            else
            {
                _room.LocalParticipant.PublishData(data, targets, reliable, topic);
            }
        }

        private async UniTask SendEventAsFile(byte[] data, string[] targets, string topic)
        {
            var filePath = Path.Join(Application.dataPath, DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff"));
            File.WriteAllBytes(filePath, data);
            var options = new LiveKit.StreamByteOptions()
            {
                Topic = "large-events",
                Attributes = new Dictionary<string, string>() { { "custom-topic", topic } }
            };

            options.DestinationIdentities.AddRange(targets);
            await _room.LocalParticipant.SendFile(filePath, options);
            File.Delete(filePath);
        }

        public void Dispose()
        {
            Debug.Log("EP: DISPOSING");
            _room?.Dispose();
            _room = null;
        }
    }
}