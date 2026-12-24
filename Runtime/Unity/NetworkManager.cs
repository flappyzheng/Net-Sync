#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;

namespace NetSync
{
    /// <summary>
    /// 网络管理器（对应 Mirror NetworkManager，但基于自己的 <see cref="NetWorld"/> + 内置传输）。
    /// 挂在场景对象上，由 BattleNetworkModeManager 按 BattleNetworkSetting 调用 StartHost / StartClient / StartServer。
    /// Update 驱动 NetWorld.Tick（收包 + 20Hz SyncVar 差异下发）。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class NetworkManager : MonoBehaviour
    {
        [SerializeField] private int _port = 28800;

        [SerializeField] private string _address = "127.0.0.1";

        [SerializeField] private int _maxConnections = 8;

        [SerializeField] private NetTransportKind _transportKind = NetTransportKind.WebSocket;

        [SerializeField] private string _webSocketPath = "/";

        /// <summary>服务端 WebSocket 握手校验（路径 + 查询串 → null 放行 / 非空拒绝原因），可选。</summary>
        public Func<string, string?>? PathValidator { get; set; }

        /// <summary>客户端握手令牌（Tcp / Kcp 作为首个握手帧发送；WebSocket 用 WebSocketPath 查询串），可选。</summary>
        public string Token { get; set; } = string.Empty;

        /// <summary>服务端 Tcp / Kcp 握手令牌校验（令牌 → null 放行 / 非空拒绝原因），可选。</summary>
        public Func<string, string?>? TokenValidator { get; set; }

        private sealed class DynamicSpawn
        {
            public GameObject GameObject = null!;
            public NetworkIdentity Identity = null!;
        }

        private static readonly Dictionary<string, GameObject> Prefabs = new Dictionary<string, GameObject>();

        private readonly Dictionary<uint, DynamicSpawn> _spawned = new Dictionary<uint, DynamicSpawn>();
        private INetTransport? _transport;

        public NetWorld? World { get; private set; }

        public static NetworkManager? Singleton { get; private set; }

        public int Port
        {
            get => _port;
            set => _port = value;
        }

        public string Address
        {
            get => _address;
            set => _address = value;
        }

        public int MaxConnections
        {
            get => _maxConnections;
            set => _maxConnections = value;
        }

        public NetTransportKind TransportKind
        {
            get => _transportKind;
            set => _transportKind = value;
        }

        public string WebSocketPath
        {
            get => _webSocketPath;
            set => _webSocketPath = value;
        }

        /// <summary>
        /// 外部注入的传输层（如 Fantasy Room 通道）：非空时 StartClient 直接使用它，不再创建内置 Transport。
        /// StartHost / StartServer 仍走 CreateTransport。
        /// </summary>
        public INetTransport? ExternalTransport { get; set; }

        private INetTransport CreateTransport()
        {
            switch (_transportKind)
            {
                case NetTransportKind.Kcp:
                    return new KcpNetTransport
                    {
                        Token = Token ?? string.Empty,
                        HandshakeTokenValidator = TokenValidator,
                    };
                case NetTransportKind.Tcp:
                    return new TcpNetTransport
                    {
                        Token = Token ?? string.Empty,
                        HandshakeTokenValidator = TokenValidator,
                    };
                default:
                    return new WebSocketNetTransport
                    {
                        Path = string.IsNullOrEmpty(_webSocketPath) ? "/" : _webSocketPath,
                        HandshakePathValidator = PathValidator,
                    };
            }
        }

        /// <summary>注册动态对象预制体（prefabKey 对应 NetworkIdentity.PrefabKey）。</summary>
        public static void RegisterPrefab(string key, GameObject prefab)
        {
            if (string.IsNullOrEmpty(key) || prefab == null) return;
            Prefabs[key] = prefab;
        }

        private void Awake()
        {
            Singleton = this;
            NetLog.Warning = message => Debug.LogWarning(message);
            NetLog.Error = message => Debug.LogError(message);
        }

        private void OnDestroy()
        {
            StopNetwork();
            if (ReferenceEquals(Singleton, this)) Singleton = null;
        }

        public void StartLocal()
        {
            PrepareWorld();
            World!.StartLocal();
            RegisterSceneObjects();
        }

        public void StartHost()
        {
            PrepareWorld();
            _transport = CreateTransport();
            World!.StartHost(_transport, _port);
            RegisterSceneObjects();
        }

        public void StartServer()
        {
            PrepareWorld();
            _transport = CreateTransport();
            World!.StartServer(_transport, _port);
            RegisterSceneObjects();
        }

        public void StartClient()
        {
            PrepareWorld();
            _transport = ExternalTransport ?? CreateTransport();
            World!.StartClient(_transport, _address, _port);
            RegisterSceneObjects();
        }

        public void StopNetwork()
        {
            World?.Stop();
            World = null;
            _transport = null;
            _spawned.Clear();
        }

        private void PrepareWorld()
        {
            StopNetwork();
            var world = new NetWorld();
            world.PrefabSpawnHandler = SpawnPrefabOnClient;
            world.PrefabDespawnHandler = DespawnPrefabOnClient;
            World = world;
        }

        private void RegisterSceneObjects()
        {
            if (World == null) return;
            var identities = FindObjectsOfType<NetworkIdentity>(true);
            for (var i = 0; i < identities.Length; i++)
            {
                var identity = identities[i];
                if (identity.NetId == 0) continue;
                World.RegisterSceneObject(identity.NetId, identity.CollectBehaviourObjects());
            }
        }

        private object[]? SpawnPrefabOnClient(uint netId, string prefabKey)
        {
            if (!Prefabs.TryGetValue(prefabKey, out var prefab) || prefab == null)
            {
                Debug.LogWarning($"[NetSync] 未注册动态预制体 prefabKey={prefabKey} netId={netId}");
                return null;
            }

            var go = Instantiate(prefab);
            var identity = go.GetComponent<NetworkIdentity>();
            if (identity == null)
            {
                Debug.LogError($"[NetSync] 动态预制体缺少 NetworkIdentity: {prefabKey}");
                Destroy(go);
                return null;
            }

            identity.AssignNetId(netId);
            _spawned[netId] = new DynamicSpawn { GameObject = go, Identity = identity };
            return identity.CollectBehaviourObjects();
        }

        private void DespawnPrefabOnClient(uint netId)
        {
            if (!_spawned.TryGetValue(netId, out var spawn)) return;
            _spawned.Remove(netId);
            if (spawn.GameObject != null) Destroy(spawn.GameObject);
        }

        private void Update()
        {
            World?.Tick(Time.unscaledDeltaTime);
        }
    }
}
