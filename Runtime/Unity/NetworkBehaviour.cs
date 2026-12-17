#nullable enable
using UnityEngine;

namespace NetSync
{
    /// <summary>
    /// Mirror NetworkBehaviour 的轻量替代基类。
    ///
    /// 用法：
    /// - 字段标 [SyncVar]：服务器改值，自动同步到客户端（可写 hook 方法）；
    /// - 方法标 [Command]：客户端用 <c>SendCommand(nameof(CmdX), ...)</c> 发给服务器执行；
    /// - 方法标 [ClientRpc]：服务器用 <c>SendClientRpc(nameof(RpcX), ...)</c> 广播给客户端；
    /// - 方法标 [TargetRpc]：服务器用 <c>SendTargetRpc(connId, nameof(RpcX), ...)</c> 发给指定客户端；
    /// - [Server] / [Client] 标在方法上：RPC 分发时校验执行端，直接调用请配合 IsServer / IsClient。
    ///
    /// 说明：没有 IL 织入，所以直接调用 CmdX(...) 不会自动发包，必须走 SendCommand；
    /// 这与 Mirror 的 weaver 不同，但换来 HybridCLR / IL2CPP 零织入、纯 .NET 服务端可复用。
    /// </summary>
    public abstract class NetworkBehaviour : MonoBehaviour, INetLifecycle
    {
        private NetworkIdentity? _identity;

        public NetworkIdentity Identity => _identity != null ? _identity : (_identity = GetComponent<NetworkIdentity>());

        public NetWorld? World => NetWorld.Active;

        public bool IsServer => World != null && World.IsServer;

        public bool IsClient => World != null && World.IsClient;

        public bool IsHost => World != null && World.IsHost;

        public bool IsClientReady => World != null && World.IsClientReady;

        public bool IsOwner => IsClient && Identity != null && World != null && Identity.OwnerConnectionId == World.LocalConnectionId;

        public uint NetId => Identity != null ? Identity.NetId : 0u;

        public virtual void OnStartServer()
        {
        }

        public virtual void OnStartClient()
        {
        }

        public virtual void OnStopServer()
        {
        }

        public virtual void OnStopClient()
        {
        }

        protected void SendCommand(string methodName, params object?[] args)
        {
            var world = World;
            if (world == null)
            {
                Debug.LogWarning($"[NetSync] SendCommand 时世界未启动: {name}.{methodName}");
                return;
            }

            world.SendCommand(this, methodName, args);
        }

        protected void SendClientRpc(string methodName, params object?[] args)
        {
            var world = World;
            if (world == null)
            {
                Debug.LogWarning($"[NetSync] SendClientRpc 时世界未启动: {name}.{methodName}");
                return;
            }

            world.SendClientRpc(this, methodName, args);
        }

        protected void SendTargetRpc(int connectionId, string methodName, params object?[] args)
        {
            var world = World;
            if (world == null)
            {
                Debug.LogWarning($"[NetSync] SendTargetRpc 时世界未启动: {name}.{methodName}");
                return;
            }

            world.SendTargetRpc(connectionId, this, methodName, args);
        }

        protected bool InvokeGuarded(string methodName, params object?[] args)
        {
            var world = World;
            return world != null && world.InvokeGuarded(this, methodName, args);
        }
    }
}
