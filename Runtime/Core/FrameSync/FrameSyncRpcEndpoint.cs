#nullable enable
using System;

namespace NetSync.FrameSync
{
    /// <summary>
    /// 纯 C# 的保留 RPC 承载对象（无 UnityEngine 依赖）。注册到 NetWorld 的保留 netId 上，
    /// 把 [Command]/[ClientRpc]/[TargetRpc] 分发到 <see cref="IFrameSyncChannelSink"/>。
    /// Unity 侧由 FrameSyncBehaviour 承担同样职责。
    /// </summary>
    public sealed partial class FrameSyncRpcEndpoint
    {
        private readonly IFrameSyncChannelSink _sink;

        public FrameSyncRpcEndpoint(IFrameSyncChannelSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        }

        // ---------------- 客户端 → 服务端 ----------------

        [Command(requiresAuthority = false)]
        public void CmdSubmitInput(byte[] payload, NetConnection? sender = null)
        {
            _sink.HandleCmdSubmitInput(sender != null ? sender.Id : -1, payload);
        }

        [Command(requiresAuthority = false)]
        public void CmdSubmitInputForFrame(int targetFrame, byte[] payload, NetConnection? sender = null)
        {
            _sink.HandleCmdSubmitInputForFrame(sender != null ? sender.Id : -1, targetFrame, payload);
        }

        [Command(requiresAuthority = false)]
        public void CmdFrameHeartbeat(int localFrame, uint stateHash, NetConnection? sender = null)
        {
            _sink.HandleCmdFrameHeartbeat(sender != null ? sender.Id : -1, localFrame, stateHash);
        }

        [Command(requiresAuthority = false)]
        public void CmdSubmitCheckpoint(int frame, byte[] state, NetConnection? sender = null)
        {
            _sink.HandleCmdSubmitCheckpoint(sender != null ? sender.Id : -1, frame, state);
        }

        [Command(requiresAuthority = false)]
        public void CmdResumeRequest(int lastFrame, uint stateHash, bool hasLocalState, NetConnection? sender = null)
        {
            _sink.HandleCmdResumeRequest(sender != null ? sender.Id : -1, lastFrame, stateHash, hasLocalState);
        }

        // ---------------- 服务端 → 客户端 ----------------

        [TargetRpc]
        public void RpcFrameStart(int startFrame, byte[] startPayload, int selfSlot)
        {
            _sink.HandleRpcFrameStart(startFrame, startPayload, selfSlot);
        }

        [ClientRpc]
        public void RpcFrameRelay(int seq, int frame, int senderId, byte[] payload)
        {
            _sink.HandleRpcFrameRelay(seq, frame, senderId, payload);
        }

        [ClientRpc]
        public void RpcFrameBundle(int frame, byte[] inputsBlob)
        {
            _sink.HandleRpcFrameBundle(frame, inputsBlob);
        }

        [ClientRpc]
        public void RpcFrameHeartbeat(int serverFrame, int lastSeq)
        {
            _sink.HandleRpcFrameHeartbeat(serverFrame, lastSeq);
        }

        [ClientRpc]
        public void RpcTimeAdjust(int expectedLocalFrame, int serverElapsedMs)
        {
            _sink.HandleRpcTimeAdjust(expectedLocalFrame, serverElapsedMs);
        }

        [ClientRpc]
        public void RpcPhaseChanged(byte phase)
        {
            _sink.HandleRpcPhaseChanged(phase);
        }

        [TargetRpc]
        public void RpcResumeResponse(byte mode, int fromFrame, int toFrame, int checkpointFrame, byte[] checkpointState)
        {
            _sink.HandleRpcResumeResponse(mode, fromFrame, toFrame, checkpointFrame, checkpointState);
        }

        [TargetRpc]
        public void RpcFrameDelta(int startFrame, byte[] bundlesBlob)
        {
            _sink.HandleRpcFrameDelta(startFrame, bundlesBlob);
        }

        [TargetRpc]
        public void RpcRequestCheckpoint(int frame)
        {
            _sink.HandleRpcRequestCheckpoint(frame);
        }

        [TargetRpc]
        public void RpcResyncRequired(int fromFrame)
        {
            _sink.HandleRpcResyncRequired(fromFrame);
        }

        [TargetRpc]
        public void RpcMatchAbort(int reason)
        {
            _sink.HandleRpcMatchAbort(reason);
        }
    }
}
