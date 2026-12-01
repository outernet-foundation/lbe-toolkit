using FofX.Stateful;
using UnityEngine;

namespace Outernet.LBEToolkit.Example
{
    public class ExampleState : StateObject
    {
        public StateValue<bool> vpsInitialized { get; private set; }
        public StateValue<string> apiUrl { get; private set; }
        public StateValue<bool> offlineMode { get; private set; }
        public StateValue<string> roomName { get; private set; }
        public StateValue<bool> shouldBeConnectedToRoom { get; private set; }
        public StateValue<bool> connectedToRoom { get; private set; }
        public StateValue<string> connectionError { get; private set; }
        public StateValue<int> playerId { get; private set; }
        public StateValue<int> hostId { get; private set; }
        public SynchronizedState synchronizedState { get; private set; }
    }

    public class SynchronizedState : StateObject
    {
        public StateDictionary<int, PlayerData> players { get; private set; }
    }

    public class PlayerData : StateObject
    {
        public int playerId { get; private set; }
        public StateValue<string> name { get; private set; }
        public StateValue<Color> color { get; private set; }
        public StateValue<Vector3> position { get; private set; }
        public StateValue<Quaternion> rotation { get; private set; }
    }
}