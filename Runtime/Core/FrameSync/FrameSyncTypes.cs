#nullable enable
using System;

namespace NetSync.FrameSync
{
    /// <summary>单条逻辑帧输入（框架不懂 Payload 内容）。</summary>
    [Serializable]
    public struct FrameInput
    {
        /// <summary>服务端分配全局递增（从 1）。</summary>
        public int Seq;

        /// <summary>所属逻辑帧。</summary>
        public int Frame;

        /// <summary>参与者槽位 0..MaxPlayers-1。</summary>
        public int SenderId;

        /// <summary>接入项目定义的输入载荷字节。</summary>
        public byte[] Payload;
    }

    /// <summary>某个逻辑帧的完整输入集合（空帧 Inputs 为空数组）。</summary>
    [Serializable]
    public struct FrameBundle
    {
        public int Frame;

        public FrameInput[] Inputs;
    }

    internal static class FrameSyncRpc
    {
        // 保留方法名（Part A §4.9）
        public const string CmdSubmitInput = "CmdSubmitInput";
        public const string CmdSubmitInputForFrame = "CmdSubmitInputForFrame";
        public const string CmdFrameHeartbeat = "CmdFrameHeartbeat";
        public const string CmdSubmitCheckpoint = "CmdSubmitCheckpoint";
        public const string CmdResumeRequest = "CmdResumeRequest";

        public const string RpcFrameStart = "RpcFrameStart";
        public const string RpcFrameRelay = "RpcFrameRelay";
        public const string RpcFrameBundle = "RpcFrameBundle";
        public const string RpcFrameHeartbeat = "RpcFrameHeartbeat";
        public const string RpcTimeAdjust = "RpcTimeAdjust";
        public const string RpcPhaseChanged = "RpcPhaseChanged";
        public const string RpcResumeResponse = "RpcResumeResponse";
        public const string RpcFrameDelta = "RpcFrameDelta";
        public const string RpcRequestCheckpoint = "RpcRequestCheckpoint";
        public const string RpcResyncRequired = "RpcResyncRequired";
        public const string RpcMatchAbort = "RpcMatchAbort";

        /// <summary>框架内置 RPC 承载对象的保留 netId。</summary>
        public const uint HostNetId = 0x4653594Eu;

        public const int MaxPayloadBytes = 8 * 1024 * 1024;

        public static readonly byte[] EmptyBytes = Array.Empty<byte>();
    }

    /// <summary>帧同步通道内部回调接口（纯 C# RPC 承载对象与 Unity FrameSyncBehaviour 共用）。</summary>
    public interface IFrameSyncChannelSink
    {
        void HandleCmdSubmitInput(int senderConnId, byte[] payload);

        void HandleCmdSubmitInputForFrame(int senderConnId, int targetFrame, byte[] payload);

        void HandleCmdFrameHeartbeat(int senderConnId, int localFrame, uint stateHash);

        void HandleCmdSubmitCheckpoint(int senderConnId, int frame, byte[] state);

        void HandleCmdResumeRequest(int senderConnId, int lastFrame, uint stateHash, bool hasLocalState);

        void HandleRpcFrameStart(int startFrame, byte[] startPayload, int selfSlot);

        void HandleRpcFrameRelay(int seq, int frame, int senderId, byte[] payload);

        void HandleRpcFrameBundle(int frame, byte[] inputsBlob);

        void HandleRpcFrameHeartbeat(int serverFrame, int lastSeq);

        void HandleRpcTimeAdjust(int expectedLocalFrame, int serverElapsedMs);

        void HandleRpcPhaseChanged(byte phase);

        void HandleRpcResumeResponse(byte mode, int fromFrame, int toFrame, int checkpointFrame, byte[] checkpointState);

        void HandleRpcFrameDelta(int startFrame, byte[] bundlesBlob);

        void HandleRpcRequestCheckpoint(int frame);

        void HandleRpcResyncRequired(int fromFrame);

        void HandleRpcMatchAbort(int reason);
    }

    /// <summary>Unity FrameSyncBehaviour 等外部 RPC 承载对象接入钩子：通道构造时把自己交给宿主。</summary>
    public interface IFrameSyncBehaviourHost
    {
        void AttachSink(IFrameSyncChannelSink sink);
    }

    /// <summary>非泛型通道控制面（供 FrameSyncNetworkManager 等转发）。</summary>
    public interface IFrameSyncChannel
    {
        int LocalFrame { get; }

        int ServerFrame { get; }

        bool IsCatchingUp { get; }

        FrameSyncPhase Phase { get; }

        void RebindWorld(NetWorld world);

        void StartMatch(int startFrame, byte[] startPayload);

        void Pause();

        void Resume();

        void EndMatch(int finalFrame);

        void RequestCheckpoint(int connectionId, int frame);

        void RequestResync(int slot, int frame);

        FrameBundle[] GetFrameLogSnapshot(int fromFrame, int toFrame);

        byte[]? GetStartPayload();

        bool TryGetCheckpoint(int frame, out byte[] state);

        void Tick(float deltaSeconds);

        void OnTransportConnected();

        void OnTransportDisconnected();
    }
}
