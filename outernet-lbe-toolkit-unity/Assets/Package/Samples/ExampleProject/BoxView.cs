using System;
using ObserveThing;
using UnityEngine;

namespace Outernet.LBEToolkit.Example
{
    public class BoxView : MonoBehaviour
    {
        public Renderer boxRenderer;
        private bool _isMine;
        private Vector3 _targetPosition;
        private Quaternion _targetRotation;
        private Vector3 _targetScale;
        private IDisposable _subscriptions;

        private void Update()
        {
            if (_isMine)
            {
                transform.localPosition = Vector3.Lerp(transform.localPosition, _targetPosition, Time.deltaTime * 16f);
                transform.localRotation = Quaternion.Lerp(transform.localRotation, _targetRotation, Time.deltaTime * 16f);
                transform.localScale = Vector3.Lerp(transform.localScale, _targetScale, Time.deltaTime * 16f);
            }
            else
            {
                transform.localPosition = _targetPosition;
                transform.localRotation = _targetRotation;
                transform.localScale = _targetScale;
            }
        }

        private void OnDestroy()
        {
            _subscriptions?.Dispose();
        }

        public void Setup(int boxId)
        {
            var state = ExampleLBE.State.synchronizedState.boxes[boxId];

            _subscriptions = new ComposedDisposable(
                state.localPosition.Subscribe(x => transform.localPosition = x),
                state.localRotation.Subscribe(x => transform.localRotation = x),
                state.localScale.Subscribe(x => transform.localScale = x),
                state.color.Subscribe(x => boxRenderer.material.color = x),
                Operators.ObservableCombineValues(
                    ExampleLBE.State.playerId,
                    state.ownerId,
                    (playerId, ownerId) => playerId == ownerId
                ).Subscribe(x => _isMine = x)
            );
        }
    }
}