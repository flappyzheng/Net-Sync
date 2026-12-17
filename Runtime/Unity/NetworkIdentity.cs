#nullable enable
using System.Collections.Generic;
using UnityEngine;

namespace NetSync
{
    /// <summary>
    /// 网络对象身份（对应 Mirror NetworkIdentity）。挂在场景对象或动态预制体根上，
    /// 同对象上的所有 <see cref="NetworkBehaviour"/> 共享这一个 netId。
    /// - 场景对象：_netId 必须非 0 且服务端/客户端场景里一致（例如 BattleHost 填 1）；
    /// - 动态对象：服务端调用 <see cref="Spawn"/> 推送 Spawn，客户端由 NetworkManager 的预制体工厂实例化。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class NetworkIdentity : MonoBehaviour
    {
        [SerializeField] private uint _netId = 1;

        [SerializeField] private string _prefabKey = string.Empty;

        private NetworkBehaviour[]? _behaviours;

        public uint NetId => _netId;

        public string PrefabKey => _prefabKey;

        public int OwnerConnectionId { get; internal set; } = -1;

        public bool IsSpawned
        {
            get
            {
                var world = NetWorld.Active;
                return world != null
                       && world.Objects.TryGetValue(_netId, out var obj)
                       && obj.IsSpawned;
            }
        }

        internal void AssignNetId(uint netId)
        {
            _netId = netId;
        }

        internal NetworkBehaviour[] CollectBehaviours()
        {
            return _behaviours ??= GetComponents<NetworkBehaviour>();
        }

        internal object[] CollectBehaviourObjects()
        {
            var behaviours = CollectBehaviours();
            var result = new object[behaviours.Length];
            for (var i = 0; i < behaviours.Length; i++) result[i] = behaviours[i];
            return result;
        }

        /// <summary>服务端动态生成该对象（场景对象由 NetworkManager 启动时自动注册，无需调用）。</summary>
        public void Spawn()
        {
            var world = NetWorld.Active;
            if (world == null || !world.IsServer)
            {
                Debug.LogWarning($"[NetSync] Spawn 只能在服务器 / Host 调用: {name}");
                return;
            }

            world.SpawnDynamic(_prefabKey, CollectBehaviourObjects(), _netId == 0 ? 0 : _netId);
        }
    }
}
