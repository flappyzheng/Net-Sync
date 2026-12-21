#nullable enable
using System;
using System.Collections.Generic;

namespace NetSync.FrameSync
{
    /// <summary>回放快照：Frame 对应状态 S(Frame)（已执行完 0..Frame-1 后的世界状态），State 由业务 CaptureState 产生。</summary>
    [Serializable]
    public struct FrameSyncReplaySnapshot
    {
        public int Frame;
        public byte[] State;
    }

    /// <summary>
    /// 帧同步录像（输入序列 + 可选周期快照 + 起始载荷）。
    /// 录像 = StartPayload（初始状态种子）+ StartFrame..EndFrame 的每帧输入集合 + 可选快照（用于 SeekReplay 向后跳帧）。
    /// 线格式固定（Encode / Decode），与 FrameSyncOptions.ProtocolVersion 无关，自身带 FormatVersion。
    /// </summary>
    [Serializable]
    public sealed class FrameSyncReplay
    {
        public const int FormatVersion = 1;

        public int Format = FormatVersion;
        public FrameSyncPolicy Policy;
        public int TickMs;
        public int StartFrame;
        public byte[] StartPayload = Array.Empty<byte>();
        public int EndFrame = -1;
        public FrameBundle[] Bundles = Array.Empty<FrameBundle>();
        public FrameSyncReplaySnapshot[] Snapshots = Array.Empty<FrameSyncReplaySnapshot>();

        public byte[] Encode()
        {
            var w = new NetWriter(128);
            w.WriteInt(Format);
            w.WriteByte((byte)Policy);
            w.WriteInt(TickMs);
            w.WriteInt(StartFrame);
            WriteBlob(w, StartPayload);
            w.WriteInt(EndFrame);
            var bundlesBlob = FrameSyncCodec.EncodeBundles(Bundles ?? Array.Empty<FrameBundle>());
            WriteBlob(w, bundlesBlob);
            var snapshots = Snapshots ?? Array.Empty<FrameSyncReplaySnapshot>();
            w.WriteInt(snapshots.Length);
            for (var i = 0; i < snapshots.Length; i++)
            {
                w.WriteInt(snapshots[i].Frame);
                WriteBlob(w, snapshots[i].State ?? Array.Empty<byte>());
            }

            return w.ToArray();
        }

        public static FrameSyncReplay Decode(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) throw new FormatException("FrameSyncReplay: empty data");
            var r = new NetReader(bytes);
            var format = r.ReadInt();
            if (format != FormatVersion) throw new FormatException($"FrameSyncReplay: unsupported format {format}");
            var replay = new FrameSyncReplay
            {
                Format = format,
                Policy = (FrameSyncPolicy)r.ReadByte(),
                TickMs = r.ReadInt(),
                StartFrame = r.ReadInt(),
                StartPayload = ReadBlob(r),
                EndFrame = r.ReadInt(),
            };
            var bundlesBlob = ReadBlob(r);
            replay.Bundles = FrameSyncCodec.DecodeBundles(bundlesBlob);
            var snapshotCount = r.ReadInt();
            if (snapshotCount < 0 || snapshotCount > 1_000_000) throw new FormatException("FrameSyncReplay: invalid snapshot count");
            var snapshots = new FrameSyncReplaySnapshot[snapshotCount];
            for (var i = 0; i < snapshotCount; i++)
            {
                var frame = r.ReadInt();
                var state = ReadBlob(r);
                snapshots[i] = new FrameSyncReplaySnapshot { Frame = frame, State = state };
            }

            replay.Snapshots = snapshots;
            return replay;
        }

        private static void WriteBlob(NetWriter w, byte[]? data)
        {
            var len = data != null ? data.Length : 0;
            if (len > MaxBlobBytes) throw new InvalidOperationException($"FrameSyncReplay: blob too large {len} > {MaxBlobBytes}");
            w.WriteInt(len);
            if (len > 0) w.WriteBytes(data!, 0, len);
        }

        private static byte[] ReadBlob(NetReader r)
        {
            var len = r.ReadInt();
            if (len < 0 || len > MaxBlobBytes) throw new FormatException("FrameSyncReplay: invalid blob length " + len);
            if (len == 0) return Array.Empty<byte>();
            var data = r.ReadRawBytes(len);
            return data;
        }

        internal const int MaxBlobBytes = FrameSyncRpc.MaxPayloadBytes * 8;
    }
}
