using System;
using System.Collections.Generic;
using System.Linq;
using FofX.Stateful;
using UnityEngine;

namespace Outernet.LBEToolkit.StateSynchronization
{
    public class SyncAttribute : Attribute { }
    public class DoNotSyncAttribute : Attribute { }

    public class PathData
    {
        public uint id { get; }
        public string signature { get; }
        public string[] pathSegments { get; }
        public Serializer[] keySerializers { get; }

        public PathData(uint id, string signature, Serializer[] keySerializers)
        {
            this.id = id;
            this.signature = signature;
            this.pathSegments = signature.Split('/').ToArray();
            this.keySerializers = keySerializers;
        }
    }

    public class PathIDManifest<T> where T : class, IStateNode, new()
    {
        private static List<string> _signatureBuilder = new List<string>();
        private static Dictionary<Type, Func<object>> _defaultInstanceConstructors = new Dictionary<Type, Func<object>>()
        {
            { typeof(string), () => "DEFAULT" },
        };

        private Dictionary<uint, PathData> _pathDataById = new Dictionary<uint, PathData>();
        private Dictionary<string, PathData> _pathDataBySignature = new Dictionary<string, PathData>();

        private uint _nextPathID = 0;
        private List<Serializer> _keySerializerBuffer = new List<Serializer>();
        private List<string> _pathSegmentBuffer = new List<string>();

        public PathIDManifest(string rootName = "root")
        {
            var root = new T();
            root.Initialize(new ObserveThing.ObservationContext(), new DefaultLogger() { logLevel = LogLevel.None }, rootName);
            PopulatePathData(root, false, false);

            Debug.Log("EP: PATHS\n" + string.Join("\n", _pathDataBySignature.Keys));
        }

        private void PopulatePathData(IStateNode node, bool include, bool childOfUnsyncedCollection)
        {
            if (node.isView)
                return;

            if (node.attributes.Any(x => x is SyncAttribute))
                include = true;

            if (node.attributes.Any(x => x is DoNotSyncAttribute))
                include = false;

            if (!(node is StateObject) && include)
            {
                if (childOfUnsyncedCollection)
                {
                    Debug.LogWarning($"Node is part of an unsynced collection and will be ignored. Signature: {GetPathSignature(node)}");
                }
                else
                {
                    var pathData = PathDataFromState(node);
                    _pathDataById.Add(pathData.id, pathData);
                    _pathDataBySignature.Add(pathData.signature, pathData);
                }
            }

            if (node is IStateList list)
            {
                if (!include)
                    childOfUnsyncedCollection = true;

                var element = list.Add();
                PopulatePathData(element, include, childOfUnsyncedCollection);
            }
            else if (node is IStateDictionary dict)
            {
                if (!include)
                    childOfUnsyncedCollection = true;

                object key = null;

                if (dict.keyType.IsValueType)
                {
                    key = Activator.CreateInstance(dict.keyType);
                }
                else if (_defaultInstanceConstructors.TryGetValue(dict.keyType, out var constructor))
                {
                    key = constructor();
                }
                else
                {
                    key = Activator.CreateInstance(dict.keyType);
                }

                var element = dict.Add(key);
                PopulatePathData(element, include, childOfUnsyncedCollection);
            }
            else
            {
                foreach (var child in node.children.OrderBy(x => x.nodeName))
                    PopulatePathData(child, include, childOfUnsyncedCollection);
            }
        }

        private PathData PathDataFromState(IStateNode state)
        {
            var id = _nextPathID;
            _nextPathID++;

            var currUpstream = state;

            while (currUpstream != null)
            {
                if (currUpstream.parent != null)
                {
                    if (currUpstream.parent is IStateList)
                    {
                        _keySerializerBuffer.Add(Serialization.GetSerializer(typeof(int)));
                        _pathSegmentBuffer.Add("*");
                        currUpstream = currUpstream.parent;
                        continue;
                    }
                    else if (currUpstream.parent is IStateDictionary dictionary)
                    {
                        _keySerializerBuffer.Add(Serialization.GetSerializer(dictionary.keyType));
                        _pathSegmentBuffer.Add("*");
                        currUpstream = currUpstream.parent;
                        continue;
                    }
                }

                _pathSegmentBuffer.Add(currUpstream.nodeName);
                currUpstream = currUpstream.parent;
            }

            _keySerializerBuffer.Reverse();
            _pathSegmentBuffer.Reverse();

            var result = new PathData(id, string.Join("/", _pathSegmentBuffer), _keySerializerBuffer.ToArray());

            _pathSegmentBuffer.Clear();
            _keySerializerBuffer.Clear();

            return result;
        }

        public PathData GetPathData(uint id)
            => _pathDataById[id];

        public PathData GetPathData(string pathSignature)
            => _pathDataBySignature[pathSignature];

        public bool TryGetPathData(uint id, out PathData pathData)
            => _pathDataById.TryGetValue(id, out pathData);

        public bool TryGetPathData(string pathSignature, out PathData pathData)
            => _pathDataBySignature.TryGetValue(pathSignature, out pathData);

        public bool HasPathDataForNode(IStateNode node)
        {
            var signature = GetPathSignature(node);
            return _pathDataBySignature.ContainsKey(signature);
        }

        public bool TryGetPathDataForNode(IStateNode node, out PathData pathData)
        {
            var signature = GetPathSignature(node);
            return _pathDataBySignature.TryGetValue(signature, out pathData);
        }

        public string GetPathSignature(IStateNode node)
        {
            var currUpstream = node;

            try
            {
                while (currUpstream != null)
                {
                    if (currUpstream.parent is IStateList || currUpstream.parent is IStateDictionary)
                    {
                        _signatureBuilder.Add("*");
                    }
                    else
                    {
                        _signatureBuilder.Add(currUpstream.nodeName);
                    }

                    currUpstream = currUpstream.parent;
                }

                _signatureBuilder.Reverse();
                var result = string.Join("/", _signatureBuilder);
                return result;
            }
            finally
            {
                _signatureBuilder.Clear();
            }
        }
    }
}