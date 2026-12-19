#nullable enable
using System;

namespace NetSync.FrameSync
{
    public enum FrameSyncPolicy : byte
    {
        Relay = 0,
        Lockstep = 1,
    }

    public enum FrameSyncPhase : byte
    {
        Idle = 0,
        Running = 1,
        Paused = 2,
        Ended = 3,
    }

    public enum FrameSyncResumeMode : byte
    {
        Delta = 0,
        Checkpoint = 1,
        Full = 2,
    }

    public enum FrameSyncAbortReason : byte
    {
        ResumeFailed = 0,
        ResyncExhausted = 1,
        ProtocolError = 2,
    }

    [Serializable]
    public struct FrameSyncOptions
    {
        /// <summary>帧同步协议版本（写入 RpcFrameStart 头部，两端不一致拒绝）。</summary>
        public const int ProtocolVersion = 1;

        public FrameSyncPolicy Policy;
        public int TickMs;
        public int InputDelayFrames;
        public int HeartbeatIntervalFrames;
        public int ChecksumIntervalFrames;
        public int CheckpointIntervalFrames;
        public int MaxFramesPerMessage;
        public int LogRetentionFrames;
        public int WaitInputTimeoutFrames;
        public int MaxPlayers;
        public int ResumeTimeoutMs;
        public bool AutoRequestCheckpoint;
        public int MaxCatchUpStepsPerTick;
        public int MaxInputsPerFrame;
        public int MaxPendingClientInputs;

        /// <summary>文档约定默认值。结构体默认零值在构造通道时也会归一化为这些默认值（Checksum/Checkpoint 间隔 0 表示关闭）。</summary>
        public static FrameSyncOptions Default
        {
            get
            {
                return new FrameSyncOptions
                {
                    Policy = FrameSyncPolicy.Relay,
                    TickMs = 50,
                    InputDelayFrames = 2,
                    HeartbeatIntervalFrames = 10,
                    ChecksumIntervalFrames = 10,
                    CheckpointIntervalFrames = 100,
                    MaxFramesPerMessage = 64,
                    LogRetentionFrames = 0,
                    WaitInputTimeoutFrames = 10,
                    MaxPlayers = 2,
                    ResumeTimeoutMs = 10000,
                    AutoRequestCheckpoint = true,
                    MaxCatchUpStepsPerTick = 4,
                    MaxInputsPerFrame = 64,
                    MaxPendingClientInputs = 32,
                };
            }
        }

        internal FrameSyncOptions Normalize()
        {
            var o = this;
            if (o.Policy != FrameSyncPolicy.Relay && o.Policy != FrameSyncPolicy.Lockstep) o.Policy = FrameSyncPolicy.Relay;
            if (o.TickMs == 0) o.TickMs = 50;
            if (o.MaxPlayers == 0) o.MaxPlayers = 2;
            if (o.HeartbeatIntervalFrames == 0) o.HeartbeatIntervalFrames = 10;
            if (o.MaxFramesPerMessage == 0) o.MaxFramesPerMessage = 64;
            if (o.WaitInputTimeoutFrames == 0) o.WaitInputTimeoutFrames = 10;
            if (o.ResumeTimeoutMs == 0) o.ResumeTimeoutMs = 10000;
            if (o.MaxCatchUpStepsPerTick == 0) o.MaxCatchUpStepsPerTick = 4;
            if (o.MaxInputsPerFrame == 0) o.MaxInputsPerFrame = 64;
            if (o.MaxPendingClientInputs == 0) o.MaxPendingClientInputs = 32;
            if (o.Policy == FrameSyncPolicy.Relay)
            {
                o.InputDelayFrames = 0;
            }
            else if (o.InputDelayFrames == 0)
            {
                o.InputDelayFrames = 2;
            }

            return o;
        }

        internal void Validate()
        {
            if (TickMs < 16 || TickMs > 100 || 1000 % TickMs != 0)
            {
                throw new ArgumentException($"FrameSyncOptions.TickMs 非法: {TickMs}（要求 [16,100] 且 1000 % TickMs == 0）");
            }

            if (MaxPlayers < 1)
            {
                throw new ArgumentException($"FrameSyncOptions.MaxPlayers 非法: {MaxPlayers}（要求 >= 1）");
            }

            if (InputDelayFrames < 0) throw new ArgumentException($"FrameSyncOptions.InputDelayFrames 非法: {InputDelayFrames}");
            if (HeartbeatIntervalFrames < 1) throw new ArgumentException($"FrameSyncOptions.HeartbeatIntervalFrames 非法: {HeartbeatIntervalFrames}");
            if (ChecksumIntervalFrames < 0) throw new ArgumentException($"FrameSyncOptions.ChecksumIntervalFrames 非法: {ChecksumIntervalFrames}");
            if (CheckpointIntervalFrames < 0) throw new ArgumentException($"FrameSyncOptions.CheckpointIntervalFrames 非法: {CheckpointIntervalFrames}");
            if (MaxFramesPerMessage < 1) throw new ArgumentException($"FrameSyncOptions.MaxFramesPerMessage 非法: {MaxFramesPerMessage}");
            if (LogRetentionFrames < 0) throw new ArgumentException($"FrameSyncOptions.LogRetentionFrames 非法: {LogRetentionFrames}");
            if (WaitInputTimeoutFrames < 0) throw new ArgumentException($"FrameSyncOptions.WaitInputTimeoutFrames 非法: {WaitInputTimeoutFrames}");
            if (ResumeTimeoutMs < 1) throw new ArgumentException($"FrameSyncOptions.ResumeTimeoutMs 非法: {ResumeTimeoutMs}");
            if (MaxCatchUpStepsPerTick < 1) throw new ArgumentException($"FrameSyncOptions.MaxCatchUpStepsPerTick 非法: {MaxCatchUpStepsPerTick}");
            if (MaxInputsPerFrame < 1) throw new ArgumentException($"FrameSyncOptions.MaxInputsPerFrame 非法: {MaxInputsPerFrame}");
            if (MaxPendingClientInputs < 1) throw new ArgumentException($"FrameSyncOptions.MaxPendingClientInputs 非法: {MaxPendingClientInputs}");
        }
    }
}
