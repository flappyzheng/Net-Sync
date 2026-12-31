#nullable enable
using System;
using System.Collections.Generic;

namespace NetSync
{
    /// <summary>NetSync 传输层实现选择。</summary>
    public enum NetTransportKind
    {
        Tcp = 0,
        WebSocket = 1,
        Kcp = 2,
    }

    public enum NetWorldMode
    {
        None = 0,
        /// <summary>纯服务器（headless），无本地客户端</summary>
        Server = 1,
        /// <summary>纯客户端，连远端服务器</summary>
        Client = 2,
        /// <summary>Host / 单机：服务器 + 本地客户端共享同一批对象实例（可同时接受远端连接）</summary>
        Host = 3,
    }

    /// <summary>框架侧连接句柄。Host 本地客户端固定为 0，服务器无本地客户端时 LocalConnectionId 为 -1。</summary>
    public sealed class NetConnection
    {
        public int Id;
        public bool IsLocal;
        public bool IsReady;
    }

    /// <summary>对象生命周期钩子。Unity 侧由 NetworkBehaviour 实现；纯 .NET 业务类可选实现。</summary>
    public interface INetLifecycle
    {
        void OnStartServer();

        void OnStartClient();

        void OnStopServer();

        void OnStopClient();
    }

    /// <summary>一个网络对象（对应 Unity 的 NetworkIdentity）：带 netId、同步字段与 RPC 方法的组件集合。</summary>
    public sealed class NetObject
    {
        public uint NetId;
        public string PrefabKey = string.Empty;
        public int OwnerConnectionId = -1;
        public bool IsSpawned;
        public bool IsSceneObject;
        public bool IsDynamic;

        public readonly List<NetBehaviourState> Behaviours = new List<NetBehaviourState>();

        public NetObject(uint netId, string prefabKey = "", bool isSceneObject = false)
        {
            NetId = netId;
            PrefabKey = prefabKey ?? string.Empty;
            IsSceneObject = isSceneObject;
        }

        public NetBehaviourState AddBehaviour(object target)
        {
            var state = new NetBehaviourState(target);
            Behaviours.Add(state);
            return state;
        }
    }

    /// <summary>单个组件（NetworkBehaviour 或普通业务类）的运行时同步状态。</summary>
    public sealed class NetBehaviourState
    {
        public readonly object Target;
        internal readonly NetMeta Meta;
        /// <summary>源生成器生成的快速路径；为空时回退反射。</summary>
        internal readonly INetSyncGenerated? Generated;
        /// <summary>每 tick 序列化复用的 scratch writer，稳态下零分配。</summary>
        internal readonly NetWriter ScratchWriter = new NetWriter(64);
        internal byte[]? LastSentBytes;
        /// <summary>Host/Local 触发生成代码 hook 时保存的上一份状态字节（复用缓冲）。</summary>
        internal byte[]? HookOldBytes;
        internal bool HasSentState;
        internal object?[]? HookValues;

        public NetBehaviourState(object target)
        {
            Target = target;
            Meta = NetMeta.For(target.GetType());
            Generated = target as INetSyncGenerated;
        }

        internal int IndexOf(object owner)
        {
            var obj = owner as NetObject;
            return -1;
        }
    }

    /// <summary>可选传输层能力：服务端主动断开指定连接（NetWorld.DisconnectConnection 会调用）。</summary>
    public interface IClientConnectionCloser
    {
        void DisconnectClient(int connectionId);
    }

    /// <summary>
    /// 可选传输层能力：同一条消息一次发给多个连接（[ClientRpc]、[SyncVar]、生成/销毁对象的广播会调用）。
    /// 底层需要再打包的传输层（例如把帧装进自己的协议消息）可以借此只打包一次；不实现时逐个调用 SendToClient。
    /// </summary>
    public interface IClientBroadcaster
    {
        /// <param name="connectionIds">只在本次调用内有效，不要保存。</param>
        void SendToClients(IReadOnlyList<int> connectionIds, byte[] payload);
    }

    /// <summary>
    /// 传输层抽象：只负责可靠有序的字节帧收发与连接事件。
    /// 实现：TcpNetTransport（独立进程/局域网/专用服）、Loopback（测试）、后续可接 Fantasy 房间通道。
    /// 所有事件都在主线程 Poll() 内派发。
    /// </summary>
    public interface INetTransport
    {
        event Action<int>? ClientConnected;

        event Action<int>? ClientDisconnected;

        /// <summary>服务端：connId 为连接 id；客户端：connId 固定为 0。</summary>
        event Action<int, byte[]>? DataReceived;

        bool IsServerActive { get; }

        bool IsClientActive { get; }

        bool IsClientConnected { get; }

        void StartServer(int port);

        void StartClient(string host, int port);

        void Stop();

        void SendToClient(int connectionId, byte[] payload);

        void SendToServer(byte[] payload);

        void Poll();
    }
}
