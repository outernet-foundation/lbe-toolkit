using System;
using FofX.Stateful;
using ObserveThing;
using Outernet.LBEToolkit.Localization;
using UnityEngine;
using Placeframe.Core;
using Cysharp.Threading.Tasks;
using System.Linq;
using Placeframe.Auth;
using System.Threading;
using Outernet.LBEToolkit.StateSynchronization;
using Unity.Mathematics;
using Nessle;

using static Nessle.Props;

namespace Outernet.LBEToolkit.Example
{
    public class ExampleLBE : MonoBehaviour
    {
        public static ExampleState State { get; private set; }
        public static Transform ReferenceFrame => _instance.transform;

        private static ExampleLBE _instance;

        public bool runInOfflineMode;

        [ToggleGroup(nameof(runInOfflineMode), invert: true, disable: true)]
        public string apiUrl;

        public AuthorizationProvider authorizationProvider;
        public CameraProviderComponent cameraProvider;
        public LocalizationMapProviderComponent localizationMapProvider;
        public SceneViewManager sceneViewManager;
        public float localizationInterval;
        public UIPrimitiveSet primitiveSet;

        public double3 originEcefPosition;
        public quaternion originEcefRotation;

        public PlayerColor[] playerColors;

        [Serializable]
        public struct PlayerColor
        {
            public string name;
            public Color color;
        }

        private IRealtimeClient _realtimeClient;
        private PeerToPeerStateSyncManager<SynchronizedState> _stateSyncManager;
        private IDisposable _subscriptions;

        private void Awake()
        {
            _instance = this;
            UIBuilder.primitives = primitiveSet;

            AddSerializers(); // Add serializers for value types that aren't supported out of the box

            State = new ExampleState();
            State.Initialize(ObservationDefaults.DefaultObservationContext, new DefaultLogger());

            if (runInOfflineMode)
            {
                _realtimeClient = new OfflineRealtimeClient();
            }
            else
            {
                _realtimeClient = new SelfHostedLiveKitClient(apiUrl);
                VisualPositioningSystem.OnEcefToUnityWorldTransformUpdated += HandleEcefToUnityWorldTransformChanged;
                InitializeVPS().Forget();
            }

            _realtimeClient.onHostChanged += x => State.hostId.value = x;
            _realtimeClient.onPlayerLeftRoom += x => State.synchronizedState.players.Remove(x);
            _realtimeClient.onDisconnectedUnexpectedly += reason =>
            {
                if (State.shouldBeConnectedToRoom.value)
                {
                    ExecuteTransaction(() =>
                    {
                        State.playerId.Reset();
                        State.hostId.Reset();
                        State.synchronizedState.Reset();
                        State.connectedToRoom.Reset();
                        State.connectionError.value = $"Disconnected unexpectedly. Reason: {reason}";
                    });
                }
            };

            _stateSyncManager = new PeerToPeerStateSyncManager<SynchronizedState>(State.synchronizedState, _realtimeClient, "example", _ => sceneViewManager.WriteInitialState());

            _subscriptions = new ComposedDisposable(

                State.shouldBeConnectedToRoom.Subscribe(shouldBeConnectedToRoom =>
                {
                    if (shouldBeConnectedToRoom)
                    {
                        Connect(State.roomName.value).Forget();
                    }
                    else
                    {
                        Disconnect().Forget();
                    }
                })

            );

            State.roomName.value = "Example";
            State.playerName.value = "Player";
            State.playerColor.value = Color.red;
            State.menuOpen.value = true;

            var mainUITransform = State.menuOpen.ObservableSelect(
                open =>
                {
                    var camera = Camera.main;
                    var forward = camera.transform.forward;

                    forward.y = 0;
                    forward = forward.normalized;
                    forward.y = -0.33f;

                    var position = camera.transform.position + forward;
                    var rotation = Quaternion.LookRotation(position - camera.transform.position, Vector3.up);

                    return (position, rotation);
                }
            );

            ExampleUI.MainUI(
                layout: new()
                {
                    localPosition = mainUITransform.ObservableSelect(x => x.position),
                    localRotation = mainUITransform.ObservableSelect(x => x.rotation)
                },
                element: new() { active = State.menuOpen },
                props: new()
                {
                    roomName = State.roomName,
                    playerName = State.playerName,
                    playerColor = State.playerColor,
                    playerColors = List(playerColors.Select(x => new ExampleUI.TypedDropdownElementProps<Color>() { label = Value(x.name), value = x.color })),
                    connectionStatus = Operators.ObservableCombineValues(
                        State.shouldBeConnectedToRoom,
                        State.connectedToRoom,
                        (shouldBeConnected, connected) =>
                        {
                            if (shouldBeConnected && connected)
                                return ConnectionStatus.Connected;

                            if (shouldBeConnected && !connected)
                                return ConnectionStatus.Connecting;

                            return ConnectionStatus.Disconnected;
                        }
                    ),
                    onJoinRoomSelected = (room, name, color) =>
                    {
                        State.roomName.value = room;
                        State.playerName.value = name;
                        State.playerColor.value = color;
                        State.shouldBeConnectedToRoom.value = true;
                    },
                    onLeaveRoomSelected = () => State.shouldBeConnectedToRoom.value = false
                }
            );
        }

        private void Update()
        {
            if (_stateSyncManager.synchronized)
            {
                _stateSyncManager.SendIncrementalSync();
                _stateSyncManager.SendHighFrequencySync();
                State.roomTime.value = _stateSyncManager.roomTime;
            }
        }

        private void OnDestroy()
        {
            _subscriptions.Dispose();
            _subscriptions = null;

            _stateSyncManager?.Dispose();
            _stateSyncManager = null;

            _realtimeClient?.Dispose();
            _realtimeClient = null;
        }

        private async UniTask InitializeVPS()
        {
            if (VisualPositioningSystem.Initialized)
                throw new Exception("VisualPositioningSystem has already been initialized!");

            await UniTask.WaitUntil(() => authorizationProvider.authorized);

            VisualPositioningSystem.Initialize(
                apiUrl,
                cameraProvider,
                Debug.Log,
                Debug.LogWarning,
                Debug.LogError,
                httpMessageHandler: authorizationProvider.httpMessageHandler
            );

            VisualPositioningSystem.SetLocalizationMaps(localizationMapProvider.maps.ToArray());
            VisualPositioningSystem.StartLocalizing(localizationInterval);

            localizationMapProvider.onMapAdded += VisualPositioningSystem.AddLocalizationMap;
            localizationMapProvider.onMapRemoved += VisualPositioningSystem.RemoveLocalizationMap;
        }

        private void HandleEcefToUnityWorldTransformChanged()
        {
            var pose = VisualPositioningSystem.EcefToUnityWorld(originEcefPosition, originEcefRotation);
            transform.position = pose.position;
            transform.rotation = pose.rotation;
        }

        private void AddSerializers()
        {
            JSONSerialization.AddSerializer(
                JSONSerializers.ToDouble2,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToDouble3,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToVector2,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToVector3,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToVector4,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToQuaternion,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                JSONSerializers.ToColor,
                JSONSerializers.ToJSON
            );

            JSONSerialization.AddSerializer(
                json => DateTime.Parse(json.Value),
                value => value.ToUniversalTime().ToString("O")
            );

            JSONSerialization.AddSerializer<quaternion>(
                x => JSONSerializers.ToQuaternion(x),
                x => JSONSerializers.ToJSON(x)
            );
        }

        private async UniTask Connect(string room, CancellationToken cancellationToken = default)
        {
            try
            {
                await _realtimeClient.Connect(room, cancellationToken);
                await _stateSyncManager.AwaitInitialSync().AttachExternalCancellation(cancellationToken);

                ExecuteTransaction(() =>
                {
                    State.hostId.value = _realtimeClient.hostId;
                    State.playerId.value = _realtimeClient.playerId;
                    State.connectedToRoom.value = true;

                    var playerData = State.synchronizedState.players.Add(State.playerId.value);
                    playerData.name.value = State.playerName.value;
                    playerData.color.value = State.playerColor.value;
                });

                var playerData = State.synchronizedState.players[State.playerId.value];

                AddHighFrequencyPrimitive(playerData.position, 16);
                AddHighFrequencyPrimitive(playerData.rotation, 16);
            }
            catch (Exception exc)
            {
                if (exc is OperationCanceledException)
                    return;

                ExecuteTransaction(() =>
                {
                    State.connectionError.value = exc.Message;
                    State.connectedToRoom.value = false;
                });

                throw;
            }
        }

        private async UniTask Disconnect(CancellationToken cancellationToken = default)
        {
            try
            {
                var disconnectTask = _realtimeClient.Disconnect();

                ExecuteTransaction(() =>
                {
                    State.playerId.Reset();
                    State.hostId.Reset();
                    State.synchronizedState.Reset();
                    State.connectedToRoom.value = false;
                });

                await disconnectTask;
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception exc)
            {
                if (exc is OperationCanceledException)
                    return;

                ExecuteTransaction(() =>
                {
                    State.connectionError.value = exc.Message;
                    State.connectedToRoom.value = false;
                });

                throw;
            }
        }

        private void ExecuteTransaction(Action transaction)
            => State.context.ExecuteBatchOperation(transaction);


        public static void AddHighFrequencyPrimitive(IStateValue primitive, byte syncRate)
        {
            if (!primitive.nodePath.StartsWith(State.synchronizedState.nodePath))
                throw new Exception($"Only children of {State.synchronizedState.nodePath} can be added as high frequency primitives");

            _instance._stateSyncManager.AddHighFrequencyPrimitive(primitive.nodePath.Substring(State.synchronizedState.nodePath.Length), syncRate);
        }

        public static void RemoveHighFrequencyPrimitive(IStateValue primitive)
        {
            if (!primitive.nodePath.StartsWith(State.synchronizedState.nodePath))
                throw new Exception($"Only children of {State.synchronizedState.nodePath} can be added as high frequency primitives");

            _instance._stateSyncManager.RemoveHighFrequencyPrimitive(primitive.nodePath.Substring(State.synchronizedState.nodePath.Length));
        }
    }
}