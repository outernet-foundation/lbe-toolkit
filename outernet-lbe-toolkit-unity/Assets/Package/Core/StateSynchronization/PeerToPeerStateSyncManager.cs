using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using FofX.Stateful;
using ObserveThing;
using SimpleJSON;

using UnityEngine;

namespace Outernet.LBEToolkit.StateSynchronization
{
    public class DoNotSync : Attribute, IInheritableStateAttribute
    {
        public bool inherit { get; } = true;
    }

    public class PeerToPeerStateSyncManager<T> : IStateSyncManager where T : class, IStateNode, new()
    {
        private readonly byte REQUEST_INITIAL_SYNC_EVENT = 1;
        private readonly byte INITIAL_SYNC_EVENT = 2;
        private readonly byte INCREMENTAL_SYNC_EVENT = 3;
        private readonly byte HIGH_FREQUENCY_SYNC_EVENT = 4;
        private readonly byte HIGH_FREQUENCY_ADD_ID_EVENT = 5;
        private readonly byte HIGH_FREQUENCY_REMOVE_ID_EVENT = 6;

        public T synchronizationTarget { get; }
        public string topic { get; }
        public bool synchronized { get; private set; }
        public double roomTime => synchronized ? elapsedRoomTimeOnInitialSync + (Time.realtimeSinceStartupAsDouble - localTimeOnInitialSync) : 0;

        private IRealtimeClient _client;
        private Action<T> _initializeStateForHost;

        private MemoryStream _initSyncStream = new MemoryStream();
        private MemoryStream _incrementalSyncStream = new MemoryStream();
        private MemoryStream _highFrequencySyncStream = new MemoryStream();
        private PathIDCache<T> _pathIDCache = new PathIDCache<T>();
        private bool _applyingRemoteChanges = false;

        private uint _nextLocalFrequencyPrimitiveId = 0;
        private Dictionary<string, (int ownerId, uint primitiveId)> _localHighFrequencyPrimitives = new Dictionary<string, (int ownerId, uint primitiveId)>();
        private Dictionary<(int ownerId, uint primitiveId), HighFrequencyPrimitiveData> _highFrequencyPrimitives = new();
        private HashSet<HighFrequencyPrimitiveData> _dirtyHighFrequencyPrimitives = new();
        private HashSet<HighFrequencyPrimitiveData> _syncedHighFrequencyPrimitives = new();

        private bool _initComplete;
        private IDisposable _subscriptions;
        private TaskCompletionSource<bool> _initialSyncCompletionSource = new TaskCompletionSource<bool>();
        private CancellationTokenSource _requestInitialSyncCancellationSource = new CancellationTokenSource();

        private double elapsedRoomTimeOnInitialSync;
        private double localTimeOnInitialSync;

        private class HighFrequencyPrimitiveData
        {
            public int ownerId;
            public uint primitiveId;
            public IStateValue target;
            public Serializer serializer;
            public IDisposable subscription;
            public byte syncRate;
            public float lastSyncTime;
            public string relativePath;
        }

        public PeerToPeerStateSyncManager(T synchronizationTarget, IRealtimeClient client, string topic = default, Action<T> initializeStateForHost = default)
        {
            this.synchronizationTarget = synchronizationTarget;
            this.topic = topic;

            _client = client;
            _initializeStateForHost = initializeStateForHost;

            _incrementalSyncStream.WriteByte(INCREMENTAL_SYNC_EVENT);
            _highFrequencySyncStream.WriteByte(HIGH_FREQUENCY_SYNC_EVENT);

            _subscriptions = new ComposedDisposable(

                synchronizationTarget
                    .ObservableChildrenRecursive()
                    .ObservableWhere(x => ShouldSyncNode(x))
                    .ObservableDistinct()
                    .ObservableCombine()
                    .Subscribe(HandleSceneChanged)

            );

            _initComplete = true;

            if (_client.connected)
            {
                HandleJoinedRoom();
            }
            else
            {
                _client.onJoinedRoom += HandleJoinedRoom;
            }

            _client.onLeftRoom += HandleLeftRoom;
        }

        private void HandleJoinedRoom()
        {
            _client.onEventReceived += HandleEventReceived;
            _client.onHostChanged += HandleHostChanged;
            _client.onPlayerLeftRoom += HandlePlayerLeft;
            _client.onPlayerEnteredRoom += HandlePlayerEnteredRoom;

            if (_client.playerId == _client.hostId)
            {
                _initializeStateForHost?.Invoke(synchronizationTarget);
                localTimeOnInitialSync = Time.realtimeSinceStartupAsDouble;

                synchronized = true;
                _initialSyncCompletionSource.TrySetResult(true);
            }
            else
            {
                RequestInitialSync(_requestInitialSyncCancellationSource.Token).Forget();
            }

            AnnounceLocalHighFrequencyPrimitives();
        }

        private void HandlePlayerEnteredRoom(int playerId)
        {
            AnnounceLocalHighFrequencyPrimitives();
        }

        private void HandleLeftRoom()
        {
            synchronized = false;

            localTimeOnInitialSync = 0;
            elapsedRoomTimeOnInitialSync = 0;

            _client.onEventReceived -= HandleEventReceived;
            _client.onHostChanged -= HandleHostChanged;
            _client.onPlayerLeftRoom -= HandlePlayerLeft;
            _client.onPlayerEnteredRoom -= HandlePlayerEnteredRoom;

            _requestInitialSyncCancellationSource?.Cancel();
            _requestInitialSyncCancellationSource?.Dispose();
            _requestInitialSyncCancellationSource = new CancellationTokenSource();

            _initialSyncCompletionSource.TrySetException(new Exception("Left room before completing initial sync."));
            _initialSyncCompletionSource = new TaskCompletionSource<bool>();

            _initSyncStream = new MemoryStream();

            _incrementalSyncStream = new MemoryStream();
            _incrementalSyncStream.WriteByte(INCREMENTAL_SYNC_EVENT);

            _highFrequencySyncStream = new MemoryStream();
            _highFrequencySyncStream.WriteByte(HIGH_FREQUENCY_SYNC_EVENT);

            _applyingRemoteChanges = false;
            _nextLocalFrequencyPrimitiveId = 0;
            _localHighFrequencyPrimitives.Clear();

            foreach (var prim in _highFrequencyPrimitives.Values.ToArray())
                prim.subscription?.Dispose();

            _highFrequencyPrimitives.Clear();

            _dirtyHighFrequencyPrimitives.Clear();
            _syncedHighFrequencyPrimitives.Clear();
        }

        private async UniTask RequestInitialSync(CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                _client.SendEvent(new byte[] { REQUEST_INITIAL_SYNC_EVENT }, true, SyncTarget.Server, topic);
                await UniTask.WaitForSeconds(3f);
            }
        }

        private void HandlePlayerLeft(int playerId)
        {
            foreach (var toRemove in _highFrequencyPrimitives.Where(primitive => primitive.Key.ownerId == playerId).ToArray())
            {
                toRemove.Value.subscription.Dispose();
                _highFrequencyPrimitives.Remove(toRemove.Key);
            }
        }

        private void HandleHostChanged(int hostId)
        {
            AnnounceLocalHighFrequencyPrimitives();

            if (_client.playerId != hostId || synchronized)
                return;

            _initializeStateForHost?.Invoke(synchronizationTarget);
            localTimeOnInitialSync = Time.realtimeSinceStartupAsDouble;

            synchronized = true;
            _initialSyncCompletionSource.TrySetResult(true);

            _requestInitialSyncCancellationSource?.Cancel();
            _requestInitialSyncCancellationSource?.Dispose();
            _requestInitialSyncCancellationSource = null;
        }

        private void HandleSceneChanged(StateOperation op)
        {
            if (!_initComplete)
                return;

            if (_applyingRemoteChanges)
                return;

            if (!_client.connected)
                return;

            if (op.opType == OpType.None || op.source.isView)
                return;

            if (op.source is IStateValue valueSource &&
                _localHighFrequencyPrimitives.ContainsKey(valueSource.nodePath))
            {
                return;
            }

            WriteChange(_incrementalSyncStream, op);
        }

        private void WriteChange(MemoryStream stream, StateOperation change)
        {
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                long startPosition = writer.BaseStream.Position;
                writer.Write(default(long)); // this will be the length of the message, after we know what it is
                _pathIDCache.WritePath(change.source, synchronizationTarget, writer);
                writer.Write(change.opType == OpType.Remove);

                if (change.source is IStateValue prim)
                {
                    Serialization.GetSerializer(prim.valueType).Serialize(writer, change.param, false);
                }
                else if (change.source is IStateValueArray array)
                {
                    Serialization.GetSerializer(array.elementType).Serialize(writer, change.param, true);
                }
                else if (change.source is IStateDictionary dict)
                {
                    Serialization.GetSerializer(dict.keyType).Serialize(writer, change.param, false);
                }
                else if (change.source is IStateList list)
                {
                    Serialization.GetSerializer(typeof(int)).Serialize(writer, change.param, false);
                }
                else if (change.source is IStateValueSet set)
                {
                    Serialization.GetSerializer(set.elementType).Serialize(writer, change.param, false);
                }

                var length = writer.BaseStream.Position - startPosition;
                var endPosition = writer.BaseStream.Position;
                writer.BaseStream.Position = startPosition;
                writer.Write(length);
                writer.BaseStream.Position = endPosition;
            }
        }

        private void HandleEventReceived(int senderId, string topic, byte[] data)
        {
            if (topic != this.topic)
                return;

            var eventCode = data[0];

            if (eventCode == REQUEST_INITIAL_SYNC_EVENT)
            {
                if (_client.hostId != _client.playerId)
                    throw new Exception("Received initial sync request on non-host participant.");

                using (var writer = new BinaryWriter(_initSyncStream, Encoding.UTF8, true))
                {
                    writer.Write(INITIAL_SYNC_EVENT);
                    writer.Write(elapsedRoomTimeOnInitialSync + (Time.realtimeSinceStartupAsDouble - localTimeOnInitialSync));
                    var json = synchronizationTarget.ToJSON(x => !x.isView && ShouldSyncNode(x)).ToString();
                    writer.Write(json);

                    foreach (var highFrequencyPrimitive in _highFrequencyPrimitives.Values)
                    {
                        writer.Write(highFrequencyPrimitive.ownerId);
                        writer.Write(highFrequencyPrimitive.primitiveId);
                        writer.Write(highFrequencyPrimitive.relativePath);
                    }
                }

                _client.SendEvent(_initSyncStream.ToArray(), true, new int[] { senderId }, topic);
                _initSyncStream.SetLength(0);
            }
            else if (eventCode == INITIAL_SYNC_EVENT)
            {
                if (senderId != _client.hostId)
                    throw new Exception("Received initial sync from a non-host participant.");

                if (synchronized)
                    throw new Exception("Got duplicate initial sync event.");

                _requestInitialSyncCancellationSource?.Cancel();
                _requestInitialSyncCancellationSource?.Dispose();
                _requestInitialSyncCancellationSource = null;

                localTimeOnInitialSync = Time.realtimeSinceStartupAsDouble;

                using (var stream = new MemoryStream(data, 1, data.Length - 1))
                using (var reader = new BinaryReader(stream))
                {
                    elapsedRoomTimeOnInitialSync = reader.ReadDouble();

                    var json = reader.ReadString();

                    _applyingRemoteChanges = true;
                    synchronizationTarget.context.ExecuteBatchOperation(() => synchronizationTarget.FromJSON(JSONNode.Parse(json)));

                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        var ownerId = reader.ReadInt32();
                        var primitiveId = reader.ReadUInt32();
                        var path = reader.ReadString();
                        AddHighFrequencyPrimitiveInternal(ownerId, primitiveId, path, 0, false, false);
                    }

                    _applyingRemoteChanges = false;
                }

                synchronized = true;
                _initialSyncCompletionSource.TrySetResult(true);
            }
            else if (eventCode == INCREMENTAL_SYNC_EVENT)
            {
                if (!synchronized)
                    return;

                _applyingRemoteChanges = true;
                ApplyIncrementalSync(synchronizationTarget, _pathIDCache, data, 1);
                _applyingRemoteChanges = false;
            }
            else if (eventCode == HIGH_FREQUENCY_ADD_ID_EVENT)
            {
                var primitiveId = BitConverter.ToUInt32(data, 1);
                var path = Encoding.UTF8.GetString(data, 5, data.Length - 5);
                AddHighFrequencyPrimitiveInternal(senderId, primitiveId, path, 0, false, false);
            }
            else if (eventCode == HIGH_FREQUENCY_SYNC_EVENT)
            {
                if (!synchronized)
                    return;

                _applyingRemoteChanges = true;
                ApplyHighFrequencySync(synchronizationTarget, _highFrequencyPrimitives, senderId, data, 1);
                _applyingRemoteChanges = false;
            }
            else if (eventCode == HIGH_FREQUENCY_REMOVE_ID_EVENT)
            {
                var primitiveId = BitConverter.ToUInt32(data, 1);
                RemoveHighFrequencyPrimitiveInternal(senderId, primitiveId, false);
            }
            else
            {
                throw new Exception($"Unhandled event code {eventCode} with topic {topic}");
            }
        }

        private void AddHighFrequencyPrimitiveInternal(int ownerId, uint primitiveId, string relativePath, byte syncRate, bool isLocal, bool sendEvent)
        {
            var id = (ownerId, primitiveId);
            var primitive = default(IStateValue);
            var serializer = default(Serializer);

            if (synchronizationTarget.TryGetChild(relativePath, out var target))
            {
                primitive = (IStateValue)target;
                serializer = Serialization.GetSerializer(primitive.valueType);
            }

            var highFrequencyPrimitiveData = new HighFrequencyPrimitiveData()
            {
                ownerId = ownerId,
                primitiveId = primitiveId,
                target = primitive,
                serializer = serializer,
                syncRate = syncRate,
                relativePath = relativePath
            };

            if (_highFrequencyPrimitives.TryGetValue(id, out var existing))
            {
                existing.subscription?.Dispose();
                _highFrequencyPrimitives.Remove(id);
                _dirtyHighFrequencyPrimitives.Remove(existing);
            }

            _highFrequencyPrimitives[id] = highFrequencyPrimitiveData;

            if (primitive != null)
            {
                highFrequencyPrimitiveData.subscription = primitive.Subscribe(new ValueObserver(
                    onNext: !isLocal ? null : _ =>
                    {
                        if (!_applyingRemoteChanges)
                            _dirtyHighFrequencyPrimitives.Add(highFrequencyPrimitiveData);
                    },
                    onDispose: () => RemoveHighFrequencyPrimitiveInternal(ownerId, primitiveId, false)
                ));
            }

            if (!sendEvent)
                return;

            SendHighFrequencyAddId(highFrequencyPrimitiveData);
        }

        private void SendHighFrequencyAddId(HighFrequencyPrimitiveData highFrequencyPrimitive)
        {
            var data = new byte[Encoding.UTF8.GetByteCount(highFrequencyPrimitive.relativePath) + 5];

            data[0] = HIGH_FREQUENCY_ADD_ID_EVENT;
            data[1] = (byte)(highFrequencyPrimitive.primitiveId & 0xFF);         // Lowest byte
            data[2] = (byte)((highFrequencyPrimitive.primitiveId >> 8) & 0xFF);
            data[3] = (byte)((highFrequencyPrimitive.primitiveId >> 16) & 0xFF);
            data[4] = (byte)((highFrequencyPrimitive.primitiveId >> 24) & 0xFF); // Highest byte

            Encoding.UTF8.GetBytes(highFrequencyPrimitive.relativePath, 0, highFrequencyPrimitive.relativePath.Length, data, 5);

            _client.SendEvent(data, true, SyncTarget.Others, topic);
        }

        private void AnnounceLocalHighFrequencyPrimitives()
        {
            if (!_client.connected)
                return;

            foreach (var id in _localHighFrequencyPrimitives.Values.ToArray())
            {
                if (_highFrequencyPrimitives.TryGetValue(id, out var highFrequencyPrimitive))
                    SendHighFrequencyAddId(highFrequencyPrimitive);
            }
        }

        private void RemoveHighFrequencyPrimitiveInternal(int ownerId, uint primitiveId, bool sendEvent)
        {
            var id = (ownerId, primitiveId);

            if (!_highFrequencyPrimitives.TryGetValue(id, out var highFrequencyPrimitiveData))
                return;

            _highFrequencyPrimitives.Remove(id);
            _dirtyHighFrequencyPrimitives.Remove(highFrequencyPrimitiveData);

            highFrequencyPrimitiveData.subscription?.Dispose();

            if (!sendEvent)
                return;

            var data = new byte[5];

            data[0] = HIGH_FREQUENCY_REMOVE_ID_EVENT;
            data[1] = (byte)(highFrequencyPrimitiveData.primitiveId & 0xFF);         // Lowest byte
            data[2] = (byte)((highFrequencyPrimitiveData.primitiveId >> 8) & 0xFF);
            data[3] = (byte)((highFrequencyPrimitiveData.primitiveId >> 16) & 0xFF);
            data[4] = (byte)((highFrequencyPrimitiveData.primitiveId >> 24) & 0xFF); // Highest byte

            _client.SendEvent(data, true, SyncTarget.Others, topic);
        }

        private (int ownerId, uint primitiveId) AllocateHighFrequencyPathId()
        {
            var initialNextId = _nextLocalFrequencyPrimitiveId;
            var ownerId = _client.playerId;

            while (_nextLocalFrequencyPrimitiveId <= uint.MaxValue)
            {
                (int ownerId, uint primitiveId) id = new(ownerId, _nextLocalFrequencyPrimitiveId);
                _nextLocalFrequencyPrimitiveId++;

                if (_highFrequencyPrimitives.ContainsKey(id))
                    continue;

                return id;
            }

            _nextLocalFrequencyPrimitiveId = 0;

            while (_nextLocalFrequencyPrimitiveId < initialNextId)
            {
                (int ownerId, uint primitiveId) id = new(ownerId, _nextLocalFrequencyPrimitiveId);
                _nextLocalFrequencyPrimitiveId++;

                if (_highFrequencyPrimitives.ContainsKey(id))
                    continue;

                return id;
            }

            throw new Exception("No unused high frequency primitive id could be found.");
        }

        private void ApplyIncrementalSync(T state, PathIDCache<T> pathIDCache, byte[] data, int index = -1, int length = -1)
        {
            state.context.ExecuteBatchOperation(() =>
            {
                index = index == -1 ? 0 : index;
                length = length == -1 ? data.Length : length;

                using (var stream = new MemoryStream(data))
                using (var reader = new BinaryReader(stream))
                {
                    stream.Position = index;

                    while (stream.Position < length)
                    {
                        var startPosition = stream.Position;
                        var messageLength = reader.ReadInt64();

                        if (!pathIDCache.TryReadPath(state, reader, out var dest))
                        {
                            stream.Position = startPosition + messageLength;
                            continue;
                        }

                        var isRemove = reader.ReadBoolean();

                        if (dest is IStateValue prim)
                        {
                            prim.value = Serialization.GetSerializer(prim.valueType).Deserialize(reader, false);
                        }
                        else if (dest is IStateValueArray array)
                        {
                            array.SetValue((IEnumerable)Serialization.GetSerializer(array.elementType).Deserialize(reader, true));
                        }
                        else if (dest is IStateDictionary dict)
                        {
                            var key = Serialization.GetSerializer(dict.keyType).Deserialize(reader, false);
                            if (isRemove)
                            {
                                dict.Remove(key);
                            }
                            else
                            {
                                dict.Add(key);
                            }
                        }
                        else if (dest is IStateList list)
                        {
                            var elementIndex = (int)Serialization.GetSerializer(typeof(int)).Deserialize(reader, false);
                            if (isRemove)
                            {
                                list.RemoveAt(elementIndex);
                            }
                            else
                            {
                                list.Insert(elementIndex);
                            }
                        }
                        else if (dest is IStateValueSet set)
                        {
                            var item = Serialization.GetSerializer(set.elementType).Deserialize(reader, false);
                            if (isRemove)
                            {
                                set.Remove(item);
                            }
                            else
                            {
                                set.Add(item);
                            }
                        }
                    }
                }
            });
        }

        private void ApplyHighFrequencySync(T state, IReadOnlyDictionary<(int ownerId, uint primitiveId), HighFrequencyPrimitiveData> highFrequencyPrimitiveLookup, int ownerId, byte[] data, int index = -1, int length = -1)
        {
            state.context.ExecuteBatchOperation(() =>
            {
                index = index == -1 ? 0 : index;
                length = length == -1 ? data.Length : length;

                using (var stream = new MemoryStream(data))
                using (var reader = new BinaryReader(stream))
                {
                    stream.Position = index;

                    while (stream.Position < length)
                    {
                        var startPosition = stream.Position;
                        var messageLength = reader.ReadInt64();
                        var primitiveId = reader.ReadUInt32();

                        if (!highFrequencyPrimitiveLookup.TryGetValue(new(ownerId, primitiveId), out var highFrequencyPrimitiveData))
                        {
                            Debug.LogError($"Target state not found. Owner ID: {ownerId} Primitive ID: {primitiveId} Topic: {topic}");
                            stream.Position = startPosition + messageLength;
                            continue;
                        }

                        if (highFrequencyPrimitiveData.target == null)
                        {
                            if (state.TryGetChild(highFrequencyPrimitiveData.relativePath, out var target))
                            {
                                var primitive = (IStateValue)target;
                                highFrequencyPrimitiveData.target = primitive;
                                highFrequencyPrimitiveData.serializer = Serialization.GetSerializer(primitive.valueType);
                                highFrequencyPrimitiveData.subscription = primitive.Subscribe(new ValueObserver(
                                    onDispose: () => RemoveHighFrequencyPrimitiveInternal(ownerId, primitiveId, false)
                                ));
                            }
                            else
                            {
                                stream.Position = startPosition + messageLength;
                                continue;
                            }
                        }

                        highFrequencyPrimitiveData.target.value = highFrequencyPrimitiveData.serializer.Deserialize(reader, highFrequencyPrimitiveData.target is IStateValueArray);
                    }
                }
            });
        }

        private bool ShouldSyncNode(IStateNode state)
            => state.attributes.All(x => x is not DoNotSync);

        public UniTask AwaitInitialSync()
            => _initialSyncCompletionSource.Task.AsUniTask();

        public void SendHighFrequencySync()
        {
            using (var writer = new BinaryWriter(_highFrequencySyncStream, Encoding.UTF8, true))
            {
                foreach (var primitive in _dirtyHighFrequencyPrimitives)
                {
                    float timeBetweenSyncs = 1f / primitive.syncRate;

                    if (Time.time - primitive.lastSyncTime >= timeBetweenSyncs)
                    {
                        _syncedHighFrequencyPrimitives.Add(primitive);

                        primitive.lastSyncTime = Time.time;
                        var startPosition = writer.BaseStream.Position;

                        writer.Write(default(long)); // this will be the length of the message, after we know what it is
                        writer.Write(primitive.primitiveId);
                        primitive.serializer.Serialize(writer, primitive.target.value, primitive.target is IStateValueArray);

                        var endPosition = writer.BaseStream.Position;
                        writer.BaseStream.Position = startPosition;
                        writer.Write(endPosition - startPosition);
                        writer.BaseStream.Position = endPosition;
                    }
                }

                _dirtyHighFrequencyPrimitives.ExceptWith(_syncedHighFrequencyPrimitives);
                _syncedHighFrequencyPrimitives.Clear();

                writer.Flush();
            }

            if (_highFrequencySyncStream.Length > 1)
            {
                _client.SendEvent(_highFrequencySyncStream.ToArray(), false, SyncTarget.Others, topic);
                _highFrequencySyncStream.SetLength(0);
                _highFrequencySyncStream.WriteByte(HIGH_FREQUENCY_SYNC_EVENT);
            }
        }

        public void SendIncrementalSync()
        {
            if (_incrementalSyncStream.Length > 1)
            {
                _client.SendEvent(_incrementalSyncStream.ToArray(), true, SyncTarget.Others, topic);
                _incrementalSyncStream.SetLength(0);
                _incrementalSyncStream.WriteByte(INCREMENTAL_SYNC_EVENT);
            }
        }

        public void AddHighFrequencyPrimitive(string relativePath, byte syncRate)
        {
            if (!_client.connected)
                throw new Exception($"{nameof(AddHighFrequencyPrimitive)} is invalid when not connected to a room.");

            var absolutePath = relativePath.StartsWith("/") ? $"{synchronizationTarget.nodePath}{relativePath}" : $"{synchronizationTarget.nodePath}/{relativePath}";

            if (_localHighFrequencyPrimitives.TryGetValue(absolutePath, out var id))
            {
                var primitive = _highFrequencyPrimitives[id];
                primitive.syncRate = syncRate;
                return;
            }

            id = AllocateHighFrequencyPathId();
            _localHighFrequencyPrimitives.Add(absolutePath, id);
            AddHighFrequencyPrimitiveInternal(id.ownerId, id.primitiveId, relativePath, syncRate, true, true);
        }

        public void RemoveHighFrequencyPrimitive(string relativePath)
        {
            if (!_client.connected)
                throw new Exception($"{nameof(RemoveHighFrequencyPrimitive)} is invalid when not connected to a room.");

            var absolutePath = relativePath.StartsWith("/") ? $"{synchronizationTarget.nodePath}{relativePath}" : $"{synchronizationTarget.nodePath}/{relativePath}";
            if (!_localHighFrequencyPrimitives.TryGetValue(absolutePath, out var id))
                return;

            _localHighFrequencyPrimitives.Remove(absolutePath);
            RemoveHighFrequencyPrimitiveInternal(id.ownerId, id.primitiveId, true);
        }

        public void Dispose()
        {
            synchronized = false;
            _subscriptions?.Dispose();

            _client.onEventReceived -= HandleEventReceived;
            _client.onHostChanged -= HandleHostChanged;
            _client.onPlayerLeftRoom -= HandlePlayerLeft;
            _client.onPlayerEnteredRoom -= HandlePlayerEnteredRoom;
            _client.onJoinedRoom -= HandleJoinedRoom;

            _requestInitialSyncCancellationSource?.Cancel();
            _requestInitialSyncCancellationSource?.Dispose();
            _requestInitialSyncCancellationSource = null;

            _initialSyncCompletionSource.TrySetCanceled();

            foreach (var highFrequencyPrimitive in _highFrequencyPrimitives.Values.ToArray())
                highFrequencyPrimitive.subscription.Dispose();
        }
    }
}