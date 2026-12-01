using System;
using FofX.Stateful;
using ObserveThing;
using Outernet.LBEToolkit.Localization;
using UnityEngine;
using Placeframe.Core;
using Cysharp.Threading.Tasks;
using System.Linq;
using Placeframe.Auth;

namespace Outernet.LBEToolkit.Example
{
    public class ExampleLBE : MonoBehaviour
    {
        public static ExampleState state { get; private set; }

        public bool runInOfflineMode;

        [ToggleGroup(nameof(runInOfflineMode), invert: true, disable: true)]
        public string apiUrl;

        public AuthorizationProvider authorizationProvider;
        public CameraProviderComponent cameraProvider;
        public LocalizationMapProviderComponent localizationMapProvider;
        public float localizationInterval;


        private void Awake()
        {
            state = new ExampleState();
            state.Initialize(ObservationDefaults.DefaultObservationContext, new DefaultLogger());

            if (runInOfflineMode)
            {
                state.vpsInitialized.value = true;
            }
            else
            {
                InitializeVPS().Forget();
            }

            gameObject.AddComponent<RoomConnectionManager>();
        }

        public async UniTask InitializeVPS()
        {
            if (VisualPositioningSystem.Initialized)
                throw new Exception("VisualPositioningSystem has already been initialized!");

            await UniTask.WaitUntil(() => authorizationProvider.authorized);

            VisualPositioningSystem.Initialize(apiUrl, cameraProvider, httpMessageHandler: authorizationProvider.httpMessageHandler);
            VisualPositioningSystem.StartLocalizing(localizationInterval);
            VisualPositioningSystem.SetLocalizationMaps(localizationMapProvider.maps.ToArray());

            localizationMapProvider.onMapAdded += VisualPositioningSystem.AddLocalizationMap;
            localizationMapProvider.onMapRemoved += VisualPositioningSystem.RemoveLocalizationMap;

            state.vpsInitialized.value = true;
        }
    }
}