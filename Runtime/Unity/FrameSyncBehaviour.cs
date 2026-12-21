#nullable enable
using System;
using UnityEngine;
using NetSync.FrameSync;

namespace NetSync
{
    /// <summary>
    /// 帧同步通道的 Unity 承载组件（挂在带 NetworkIdentity 的场景对象上，同对象还需业务组件如 BattleTickRunner）。
    ///
    /// 职责：
    /// - 承载保留 RPC 方法名（§4.9），转发到 <see cref="FrameSyncChannel{TInput}"/>；
    /// - <c>[DefaultExecutionOrder(100)]</c> 晚于 <see cref="NetworkManager"/>.Update（order 0），
    ///   保证本帧收包先经 <c>NetWorld.Tick</c> → transport.Poll，再推进通道；
    /// - <c>NetWorld.Active</c> 变化（重连重建 NetWorld）时自动 <c>RebindWorld</c>，保留 LocalFrame/状态；
    /// - 客户端 transport 断开事件转发 <c>OnTransportDisconnected</c>。
    ///
    /// 通道由业务创建：<c>new FrameSyncChannel&lt;TInput&gt;(world, options, frameSyncBehaviour)</c>。
    /// </summary>
    [DefaultExecutionOrder(100)]
    [DisallowMultipleComponent]
    public sealed partial class FrameSyncBehaviour : NetworkBehaviour, IFrameSyncBehaviourHost
    {
        private IFrameSyncChannelSink? _sink;
        private IFrameSyncChannel? _channel;
        private NetWorld? _observedWorld;

        public bool HasChannel => _channel != null;

        public IFrameSyncChannel? Channel => _channel;

        public void AttachSink(IFrameSyncChannelSink sink)
        {
            _sink = sink;
            _channel = sink as IFrameSyncChannel;
            AttachWorldEvents(NetWorld.Active);
        }

        private void OnEnable()
        {
            AttachWorldEvents(NetWorld.Active);
        }

        private void OnDisable()
        {
            DetachWorldEvents();
        }

        private void OnDestroy()
        {
            // 注意：不向网络发 EndMatch（world 可能已停止），只做本地解绑
            DetachWorldEvents();
            _sink = null;
            _channel = null;
        }

        private void AttachWorldEvents(NetWorld? world)
        {
            if (ReferenceEquals(_observedWorld, world)) return;
            DetachWorldEvents();
            _observedWorld = world;
            if (world != null) world.OnClientDisconnected += HandleClientDisconnected;
        }

        private void DetachWorldEvents()
        {
            if (_observedWorld != null) _observedWorld.OnClientDisconnected -= HandleClientDisconnected;
            _observedWorld = null;
        }

        private void HandleClientDisconnected()
        {
            _channel?.OnTransportDisconnected();
        }

        private void Update()
        {
            if (_channel == null) return;
            var world = NetWorld.Active;
            if (world == null) return;

            if (!ReferenceEquals(_observedWorld, world))
            {
                AttachWorldEvents(world);
                _channel.RebindWorld(world);
            }

            _channel.Tick(Time.unscaledDeltaTime);
        }

        // ---------------- 保留 RPC 方法（客户端 → 服务端） ----------------

        [Command(requiresAuthority = false)]
        public void CmdSubmitInput(byte[] payload, NetConnection? sender = null)
        {
            _sink?.HandleCmdSubmitInput(sender != null ? sender.Id : -1, payload ?? Array.Empty<byte>());
        }

        [Command(requiresAuthority = false)]
        public void CmdSubmitInputForFrame(int targetFrame, byte[] payload, NetConnection? sender = null)
        {
            _sink?.HandleCmdSubmitInputForFrame(sender != null ? sender.Id : -1, targetFrame, payload ?? Array.Empty<byte>());
        }

        [Command(requiresAuthority = false)]
        public void CmdFrameHeartbeat(int localFrame, uint stateHash, NetConnection? sender = null)
        {
            _sink?.HandleCmdFrameHeartbeat(sender != null ? sender.Id : -1, localFrame, stateHash);
        }

        [Command(requiresAuthority = false)]
        public void CmdSubmitCheckpoint(int frame, byte[] state, NetConnection? sender = null)
        {
            _sink?.HandleCmdSubmitCheckpoint(sender != null ? sender.Id : -1, frame, state ?? Array.Empty<byte>());
        }

        [Command(requiresAuthority = false)]
        public void CmdResumeRequest(int lastFrame, uint stateHash, bool hasLocalState, NetConnection? sender = null)
        {
            _sink?.HandleCmdResumeRequest(sender != null ? sender.Id : -1, lastFrame, stateHash, hasLocalState);
        }

        // ---------------- 保留 RPC 方法（服务端 → 客户端） ----------------

        [TargetRpc]
        public void RpcFrameStart(int startFrame, byte[] startPayload, int selfSlot)
        {
            _sink?.HandleRpcFrameStart(startFrame, startPayload ?? Array.Empty<byte>(), selfSlot);
        }

        [ClientRpc]
        public void RpcFrameRelay(int seq, int frame, int senderId, byte[] payload)
        {
            _sink?.HandleRpcFrameRelay(seq, frame, senderId, payload ?? Array.Empty<byte>());
        }

        [ClientRpc]
        public void RpcFrameBundle(int frame, byte[] inputsBlob)
        {
            _sink?.HandleRpcFrameBundle(frame, inputsBlob ?? Array.Empty<byte>());
        }

        [ClientRpc]
        public void RpcFrameHeartbeat(int serverFrame, int lastSeq)
        {
            _sink?.HandleRpcFrameHeartbeat(serverFrame, lastSeq);
        }

        [ClientRpc]
        public void RpcTimeAdjust(int expectedLocalFrame, int serverElapsedMs)
        {
            _sink?.HandleRpcTimeAdjust(expectedLocalFrame, serverElapsedMs);
        }

        [ClientRpc]
        public void RpcPhaseChanged(byte phase)
        {
            _sink?.HandleRpcPhaseChanged(phase);
        }

        [TargetRpc]
        public void RpcResumeResponse(byte mode, int fromFrame, int toFrame, int checkpointFrame, byte[] checkpointState)
        {
            _sink?.HandleRpcResumeResponse(mode, fromFrame, toFrame, checkpointFrame, checkpointState ?? Array.Empty<byte>());
        }

        [TargetRpc]
        public void RpcFrameDelta(int startFrame, byte[] bundlesBlob)
        {
            _sink?.HandleRpcFrameDelta(startFrame, bundlesBlob ?? Array.Empty<byte>());
        }

        [TargetRpc]
        public void RpcRequestCheckpoint(int frame)
        {
            _sink?.HandleRpcRequestCheckpoint(frame);
        }

        [TargetRpc]
        public void RpcResyncRequired(int fromFrame)
        {
            _sink?.HandleRpcResyncRequired(fromFrame);
        }

        [TargetRpc]
        public void RpcMatchAbort(int reason)
        {
            _sink?.HandleRpcMatchAbort(reason);
        }
    }
}
