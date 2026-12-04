using UnityEngine;

using ObserveThing;
using System;
using Nessle;
using TMPro;

namespace Outernet.LBEToolkit.Example
{
    public class AvatarView : MonoBehaviour
    {
        public TMP_Text nametag;
        public SpriteRenderer arrow;

        private bool _isMine;
        private Vector3 _targetPosition;
        private Quaternion _targetRotation;
        private IDisposable _subscriptions;

        private void Update()
        {
            if (_isMine)
            {
                transform.localPosition = _targetPosition;
                transform.localRotation = _targetRotation;
            }
            else
            {
                transform.localPosition = Vector3.Lerp(transform.localPosition, _targetPosition, Time.deltaTime * 16f);
                transform.localRotation = Quaternion.Lerp(transform.localRotation, _targetRotation, Time.deltaTime * 16f);
            }
        }

        private void OnDestroy()
        {
            _subscriptions?.Dispose();
        }

        public void Setup(int ownerId)
        {
            var state = ExampleLBE.State.synchronizedState.players[ownerId];
            _subscriptions = new ComposedDisposable(
                state.position.Subscribe(x => _targetPosition = x),
                state.rotation.Subscribe(x => _targetRotation = x),
                ExampleLBE.State.playerId.Subscribe(x => _isMine = x == ownerId),
                state.name.Subscribe(name => nametag.text = name),
                state.color.Subscribe(color =>
                {
                    nametag.color = color;
                    arrow.color = color;
                })
            );
        }
    }
}