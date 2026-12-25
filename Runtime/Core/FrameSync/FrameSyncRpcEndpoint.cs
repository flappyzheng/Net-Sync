#nullable enable
using System;

namespace NetSync.FrameSync
{
    /// <summary>
    /// 纯 C# 的保留 RPC 承载对象（无 UnityEngine 依赖）。注册到 NetWorld 的保留 netId 上，
    /// 把 [Command]/[ClientRpc]/[TargetRpc] 分发到 <see cref="IFrameSyncChannelSink"/>。
    /// Unity 侧由 FrameSyncBehaviour 承担同样职责。
    ///
    /// 两种用法：
    /// 1. 框架自动模式：<see cref="FrameSyncChannel{TInput}"/> 在 rpcTarget 为空时自己 new 并注册到保留 netId；
    /// 2. 外部承载模式：纯 .NET 服务端可 <c>new FrameSyncRpcEndpoint()</c> 后作为 rpcTarget 传入通道并自行注册到
    ///    场景对象（例如 netId=1 的第 1 个 behaviour），等价 Unity 的 FrameSyncBehaviour。
    /// </summary>
    public sealed partial class FrameSyncRpcEndpoint : IFrameSyncBehaviourHost
    {
        private IFrameSyncChannelSink? _sink;
        private IFrameSyncChannel? _channel;

        /// <summary>框架自动模式：直接绑定通道 sink。</summary>
        public FrameSyncRpcEndpoint(IFrameSyncChannelSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _channel = sink as IFrameSyncChannel;
        }

        /// <summary>外部承载模式：由 <see cref="AttachSink"/> 绑定通道。</summary>
        public FrameSyncRpcEndpoint()
        {
        }

        public bool HasChannel => _channel != null;

        public IFrameSyncChannel? Channel => _channel;

        public void AttachSink(IFrameSyncChannelSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _channel = sink as IFrameSyncChannel;
        }

        /// <summary>等价 Unity FrameSyncBehaviour.Update（execution order 100）：推进通道计时/转发。</summary>
        public void Update(float deltaSeconds)
        {
            _channel?.Tick(deltaSeconds);
        }

        // ---------------- 客户端 → 服务端 ----------------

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

        // ---------------- 服务端 → 客户端 ----------------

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
