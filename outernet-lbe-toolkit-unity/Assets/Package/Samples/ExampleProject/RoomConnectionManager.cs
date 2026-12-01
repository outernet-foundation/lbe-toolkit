using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using ObserveThing;
using Outernet.LBEToolkit.StateSynchronization;
using UnityEngine;

using FofX.Stateful;

namespace Outernet.LBEToolkit.Example
{
    public class RoomConnectionManager : MonoBehaviour
    {
        private IRealtimeClient _realtimeClient;
        private PeerToPeerStateSyncManager<SynchronizedState> _stateSyncManager;
        private IDisposable _subscriptions;

        private void Awake()
        {
            AddSerializers();

            _realtimeClient = ExampleLBE.state.offlineMode.value ? new OfflineRealtimeClient() : new SelfHostedLiveKitClient(ExampleLBE.state.apiUrl.value);
            _realtimeClient.onHostChanged += x => ExampleLBE.state.hostId.value = x;
            _realtimeClient.onPlayerLeftRoom += x => ExampleLBE.state.synchronizedState.players.Remove(x);
            _realtimeClient.onDisconnectedUnexpectedly += reason =>
            {
                if (ExampleLBE.state.shouldBeConnectedToRoom.value)
                {
                    ExecuteTransaction(() =>
                    {
                        ExampleLBE.state.playerId.Reset();
                        ExampleLBE.state.hostId.Reset();
                        ExampleLBE.state.synchronizedState.Reset();
                        ExampleLBE.state.connectedToRoom.Reset();
                        ExampleLBE.state.connectionError.value = $"Disconnected unexpectedly. Reason: {reason}";
                    });
                }
            };

            _stateSyncManager = new PeerToPeerStateSyncManager<SynchronizedState>(ExampleLBE.state.synchronizedState, _realtimeClient, "example");

            _subscriptions = new ComposedDisposable(

                ExampleLBE.state.shouldBeConnectedToRoom.Subscribe(shouldBeConnectedToRoom =>
                {
                    if (shouldBeConnectedToRoom)
                    {
                        Connect(ExampleLBE.state.roomName.value).Forget();
                    }
                    else
                    {
                        Disconnect().Forget();
                    }
                })

            );
        }

        private void Update()
        {
            if (_stateSyncManager.synchronized)
            {
                _stateSyncManager.SendIncrementalSync();
                _stateSyncManager.SendHighFrequencySync();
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

            JSONSerialization.AddSerializer(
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
                    ExampleLBE.state.hostId.value = _realtimeClient.hostId;
                    ExampleLBE.state.playerId.value = _realtimeClient.playerId;
                    ExampleLBE.state.connectedToRoom.value = true;

                    var playerData = ExampleLBE.state.synchronizedState.players.Add(ExampleLBE.state.playerId.value);
                    playerData.name.value = SystemInfo.deviceName;
                });
            }
            catch (Exception exc)
            {
                if (exc is OperationCanceledException)
                    return;

                ExecuteTransaction(() =>
                {
                    ExampleLBE.state.connectionError.value = exc.Message;
                    ExampleLBE.state.connectedToRoom.value = false;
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
                    ExampleLBE.state.playerId.Reset();
                    ExampleLBE.state.hostId.Reset();
                    ExampleLBE.state.synchronizedState.Reset();
                    ExampleLBE.state.connectedToRoom.value = false;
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
                    ExampleLBE.state.connectionError.value = exc.Message;
                    ExampleLBE.state.connectedToRoom.value = false;
                });

                throw;
            }
        }

        private void ExecuteTransaction(Action transaction)
            => ExampleLBE.state.context.ExecuteBatchOperation(transaction);
    }
}