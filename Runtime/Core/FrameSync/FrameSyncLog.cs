#nullable enable
using System;
using System.Collections.Generic;

namespace NetSync.FrameSync
{
    /// <summary>服务端帧日志 + 检查点缓存（只保存业务不透明字节，不做内容校验）。</summary>
    internal sealed class FrameSyncLog
    {
        private readonly Dictionary<int, List<FrameInput>> _frames = new Dictionary<int, List<FrameInput>>();
        private readonly SortedDictionary<int, byte[]> _checkpoints = new SortedDictionary<int, byte[]>();
        private readonly int _retentionFrames;
        private readonly bool _denseFrames;

        private int _startFrame;
        private int _maxRecorded = int.MinValue;
        private int _minRetained;
        private long _inputCount;
        private long _payloadBytes;

        public FrameSyncLog(int retentionFrames, bool denseFrames)
        {
            _retentionFrames = retentionFrames < 0 ? 0 : retentionFrames;
            _denseFrames = denseFrames;
            _minRetained = 0;
        }

        public int FrameCount => _frames.Count;

        public int CheckpointCount => _checkpoints.Count;

        public long InputCount => _inputCount;

        public long PayloadBytes => _payloadBytes;

        public int MaxRecordedFrame => _maxRecorded;

        public void Reset(int startFrame)
        {
            _frames.Clear();
            _checkpoints.Clear();
            _inputCount = 0;
            _payloadBytes = 0;
            _startFrame = startFrame;
            _minRetained = startFrame;
            _maxRecorded = startFrame - 1;
        }

        /// <summary>记录一整帧（Lockstep 关闭帧 / Relay 空帧补齐）。</summary>
        public void RecordFrame(int frame, IReadOnlyList<FrameInput>? inputs)
        {
            var list = new List<FrameInput>(inputs != null ? inputs.Count : 0);
            if (inputs != null)
            {
                for (var i = 0; i < inputs.Count; i++)
                {
                    var input = inputs[i];
                    list.Add(input);
                    _inputCount++;
                    _payloadBytes += input.Payload != null ? input.Payload.Length : 0;
                }

                list.Sort(CompareInputs);
            }

            _frames[frame] = list;
            if (frame > _maxRecorded) _maxRecorded = frame;
            ApplyRetention();
        }

        /// <summary>Relay 实时追加一条已定序输入。</summary>
        public void AddInput(FrameInput input)
        {
            if (!_frames.TryGetValue(input.Frame, out var list))
            {
                list = new List<FrameInput>();
                _frames[input.Frame] = list;
            }

            list.Add(input);
            _inputCount++;
            _payloadBytes += input.Payload != null ? input.Payload.Length : 0;
            if (input.Frame > _maxRecorded) _maxRecorded = input.Frame;
            ApplyRetention();
        }

        public int GetInputCount(int frame)
        {
            return _frames.TryGetValue(frame, out var list) ? list.Count : 0;
        }

        public void EnsureFrameRecorded(int frame)
        {
            if (_frames.ContainsKey(frame)) return;
            _frames[frame] = new List<FrameInput>();
            if (frame > _maxRecorded) _maxRecorded = frame;
            ApplyRetention();
        }

        /// <summary>日志是否覆盖 [fromFrame, toFrame]（from &gt; to 视为无需补帧）。</summary>
        public bool LogCovers(int fromFrame, int toFrame)
        {
            if (fromFrame > toFrame) return true;
            if (fromFrame < _minRetained) return false;
            if (_denseFrames)
            {
                if (toFrame > _maxRecorded) return false;
                for (var f = fromFrame; f <= toFrame; f++)
                {
                    if (!_frames.ContainsKey(f)) return false;
                }

                return true;
            }

            // Relay：缺失的帧视为空帧，只要未被裁剪即可用空帧补齐
            return true;
        }

        public FrameBundle[] BuildBundles(int fromFrame, int toFrame)
        {
            if (fromFrame > toFrame) return Array.Empty<FrameBundle>();
            var count = toFrame - fromFrame + 1;
            var bundles = new FrameBundle[count];
            for (var i = 0; i < count; i++)
            {
                var frame = fromFrame + i;
                FrameInput[] inputs;
                if (_frames.TryGetValue(frame, out var list) && list.Count > 0)
                {
                    inputs = new FrameInput[list.Count];
                    for (var k = 0; k < list.Count; k++) inputs[k] = list[k];
                    Array.Sort(inputs, CompareInputs);
                }
                else
                {
                    inputs = Array.Empty<FrameInput>();
                }

                bundles[i] = new FrameBundle { Frame = frame, Inputs = inputs };
            }

            return bundles;
        }

        public void StoreCheckpoint(int frame, byte[] state)
        {
            if (state == null) return;
            var copy = new byte[state.Length];
            if (state.Length > 0) Buffer.BlockCopy(state, 0, copy, 0, state.Length);
            _checkpoints[frame] = copy;
            while (_checkpoints.Count > 2)
            {
                foreach (var kv in _checkpoints)
                {
                    _checkpoints.Remove(kv.Key);
                    break;
                }
            }
        }

        public bool TryGetCheckpoint(int frame, out byte[] state)
        {
            if (_checkpoints.TryGetValue(frame, out var stored))
            {
                state = CopyBytes(stored);
                return true;
            }

            state = Array.Empty<byte>();
            return false;
        }

        /// <summary>当前缓存的全部检查点（按帧号升序拷贝），用于导出录像。</summary>
        public List<KeyValuePair<int, byte[]>> GetCheckpoints()
        {
            var result = new List<KeyValuePair<int, byte[]>>(_checkpoints.Count);
            foreach (var kv in _checkpoints)
            {
                result.Add(new KeyValuePair<int, byte[]>(kv.Key, CopyBytes(kv.Value)));
            }

            return result;
        }

        public bool TryGetLatestCheckpointAtOrBefore(int frame, out int checkpointFrame, out byte[] state)
        {
            checkpointFrame = -1;
            state = Array.Empty<byte>();
            foreach (var kv in _checkpoints)
            {
                if (kv.Key > frame) break;
                checkpointFrame = kv.Key;
                state = CopyBytes(kv.Value);
            }

            return checkpointFrame >= 0;
        }

        private void ApplyRetention()
        {
            if (_retentionFrames <= 0 || _maxRecorded == int.MinValue) return;
            var minKeep = _maxRecorded - _retentionFrames + 1;
            if (minKeep > _minRetained) _minRetained = minKeep;
            if (_frames.Count == 0) return;

            List<int>? remove = null;
            foreach (var kv in _frames)
            {
                if (kv.Key >= _minRetained) continue;
                if (remove == null) remove = new List<int>();
                remove.Add(kv.Key);
            }

            if (remove == null) return;
            for (var i = 0; i < remove.Count; i++)
            {
                if (_frames.TryGetValue(remove[i], out var list))
                {
                    for (var k = 0; k < list.Count; k++)
                    {
                        _inputCount--;
                        _payloadBytes -= list[k].Payload != null ? list[k].Payload.Length : 0;
                    }
                }

                _frames.Remove(remove[i]);
            }
        }

        private static int CompareInputs(FrameInput a, FrameInput b)
        {
            var c = a.SenderId.CompareTo(b.SenderId);
            return c != 0 ? c : a.Seq.CompareTo(b.Seq);
        }

        private static byte[] CopyBytes(byte[] source)
        {
            if (source.Length == 0) return Array.Empty<byte>();
            var copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }
    }
}
