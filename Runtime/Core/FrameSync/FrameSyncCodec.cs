#nullable enable
using System;
using System.Collections.Generic;

namespace NetSync.FrameSync
{
    /// <summary>
    /// 帧包/输入集合编解码。线格式固定（两端必须一致）：
    /// Bundle[]: int count; count × { int frame; int inputCount; inputCount × { int seq; int senderId; int payloadLen; bytes payload } }
    /// Inputs  : int inputCount; inputCount × { int seq; int senderId; int payloadLen; bytes payload }
    /// </summary>
    public static class FrameSyncCodec
    {
        public static byte[] EncodeInputs(FrameInput[] inputs)
        {
            var count = inputs != null ? inputs.Length : 0;
            var w = new NetWriter(16 + count * 16);
            w.WriteInt(count);
            for (var i = 0; i < count; i++)
            {
                var input = inputs![i];
                w.WriteInt(input.Seq);
                w.WriteInt(input.SenderId);
                var payload = input.Payload;
                var len = payload != null ? payload.Length : 0;
                w.WriteInt(len);
                if (len > 0) w.WriteBytes(payload!, 0, len);
            }

            return w.ToArray();
        }

        public static FrameInput[] DecodeInputs(byte[]? blob, int frame)
        {
            if (blob == null || blob.Length == 0) return Array.Empty<FrameInput>();
            var r = new NetReader(blob);
            var count = r.ReadInt();
            if (count <= 0) return Array.Empty<FrameInput>();
            if (count > r.Remaining / 12) throw new InvalidOperationException("FrameSyncCodec: input count exceeds payload length");
            var result = new FrameInput[count];
            for (var i = 0; i < count; i++)
            {
                var seq = r.ReadInt();
                var senderId = r.ReadInt();
                var len = r.ReadInt();
                if (len < 0) throw new InvalidOperationException("FrameSyncCodec: negative payload length");
                var payload = len > 0 ? r.ReadRawBytes(len) : FrameSyncRpc.EmptyBytes;
                result[i] = new FrameInput { Seq = seq, Frame = frame, SenderId = senderId, Payload = payload };
            }

            return result;
        }

        public static byte[] EncodeBundles(FrameBundle[] bundles)
        {
            var count = bundles != null ? bundles.Length : 0;
            var w = new NetWriter(16 + count * 16);
            w.WriteInt(count);
            for (var i = 0; i < count; i++)
            {
                var bundle = bundles![i];
                var inputs = bundle.Inputs ?? Array.Empty<FrameInput>();
                w.WriteInt(bundle.Frame);
                w.WriteInt(inputs.Length);
                for (var k = 0; k < inputs.Length; k++)
                {
                    var input = inputs[k];
                    w.WriteInt(input.Seq);
                    w.WriteInt(input.SenderId);
                    var payload = input.Payload;
                    var len = payload != null ? payload.Length : 0;
                    w.WriteInt(len);
                    if (len > 0) w.WriteBytes(payload!, 0, len);
                }
            }

            return w.ToArray();
        }

        public static FrameBundle[] DecodeBundles(byte[]? blob)
        {
            if (blob == null || blob.Length == 0) return Array.Empty<FrameBundle>();
            var r = new NetReader(blob);
            var count = r.ReadInt();
            if (count <= 0) return Array.Empty<FrameBundle>();
            if (count > r.Remaining / 8) throw new InvalidOperationException("FrameSyncCodec: bundle count exceeds payload length");
            var result = new FrameBundle[count];
            for (var i = 0; i < count; i++)
            {
                var frame = r.ReadInt();
                var inputCount = r.ReadInt();
                if (inputCount < 0) throw new InvalidOperationException("FrameSyncCodec: negative input count");
                if (inputCount > r.Remaining / 12) throw new InvalidOperationException("FrameSyncCodec: input count exceeds payload length");
                var inputs = inputCount == 0 ? Array.Empty<FrameInput>() : new FrameInput[inputCount];
                for (var k = 0; k < inputCount; k++)
                {
                    var seq = r.ReadInt();
                    var senderId = r.ReadInt();
                    var len = r.ReadInt();
                    if (len < 0) throw new InvalidOperationException("FrameSyncCodec: negative payload length");
                    var payload = len > 0 ? r.ReadRawBytes(len) : FrameSyncRpc.EmptyBytes;
                    inputs[k] = new FrameInput { Seq = seq, Frame = frame, SenderId = senderId, Payload = payload };
                }

                result[i] = new FrameBundle { Frame = frame, Inputs = inputs };
            }

            return result;
        }
    }
}
