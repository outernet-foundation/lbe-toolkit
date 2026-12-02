using UnityEngine;

using ObserveThing;
using System;
using Nessle;
using System.Collections.Generic;

namespace Outernet.LBEToolkit.Example
{
    public class AvatarManager : MonoBehaviour
    {
        public AvatarView avatar;
        private Dictionary<int, AvatarView> _avatars = new Dictionary<int, AvatarView>();
        private PlayerData _localPlayer;
        private IDisposable _subscriptions;

        private void Awake()
        {
            _subscriptions = new ComposedDisposable(

                ExampleLBE.State.synchronizedState.players.Subscribe(
                    onAdd: kvp =>
                    {
                        var instance = Instantiate(avatar, ExampleLBE.ReferenceFrame);
                        instance.Setup(kvp.Key);
                        _avatars.Add(kvp.Key, instance);
                    },
                    onRemove: kvp =>
                    {
                        var instance = _avatars[kvp.Key];
                        _avatars.Remove(kvp.Key);
                        Destroy(instance.gameObject);
                    }
                ),

                ExampleLBE.State.synchronizedState.players.ObservableTrack(ExampleLBE.State.playerId)
                    .Subscribe(x => _localPlayer = x.keyPresent ? x.value : default)

            );
        }

        private void Update()
        {
            if (_localPlayer != null)
            {
                _localPlayer.position.value = ExampleLBE.ReferenceFrame.InverseTransformPoint(Camera.main.transform.position);
                _localPlayer.rotation.value = Quaternion.Inverse(ExampleLBE.ReferenceFrame.rotation) * Camera.main.transform.rotation;
            }
        }

        private void OnDestroy()
        {
            _subscriptions.Dispose();

            foreach (var avatar in _avatars.Values)
                Destroy(avatar);
        }
    }
}