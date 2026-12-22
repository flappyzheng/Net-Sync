#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace NetSync.FrameSync
{
    /// <summary>
    /// 帧同步字段级状态快照（业务无关容器）：业务把确定性状态展平成 path=value 字段后提交，
    /// 框架负责文本导出、二进制编解码与字段级 diff（desync 定位）。
    /// </summary>
    [Serializable]
    public sealed class FrameSyncSnapshot
    {
        private const int Magic = 0x53445342; // "BSDS"
        private const int CodecVersion = 1;
        private const int MaxFields = 200000;

        public int Frame;
        public uint Hash;
        public string[] Paths = Array.Empty<string>();
        public string[] Values = Array.Empty<string>();

        public int FieldCount => Paths.Length;

        public bool TryGetValue(string path, out string value)
        {
            for (var i = 0; i < Paths.Length; i++)
            {
                if (string.Equals(Paths[i], path, StringComparison.Ordinal))
                {
                    value = Values[i];
                    return true;
                }
            }

            value = string.Empty;
            return false;
        }

        /// <summary>完整快照文本（首行 frame/hash/fields 头，之后每行 path=value）。</summary>
        public string ToText()
        {
            var sb = new StringBuilder();
            sb.Append("frame=").Append(Frame.ToString(CultureInfo.InvariantCulture));
            sb.Append(" hash=").Append(Hash.ToString("X8", CultureInfo.InvariantCulture));
            sb.Append(" fields=").Append(FieldCount.ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');
            for (var i = 0; i < Paths.Length; i++)
            {
                sb.Append(Paths[i] ?? string.Empty);
                sb.Append('=');
                sb.Append(Values[i] ?? string.Empty);
                sb.Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>单行摘要（日志用），最多输出 maxFields 个字段。</summary>
        public string ToCompactText(int maxFields = 12)
        {
            var sb = new StringBuilder(128);
            sb.Append("frame=").Append(Frame.ToString(CultureInfo.InvariantCulture));
            sb.Append(" hash=").Append(Hash.ToString("X8", CultureInfo.InvariantCulture));
            sb.Append(" fields=").Append(FieldCount.ToString(CultureInfo.InvariantCulture));
            var count = maxFields < FieldCount ? maxFields : FieldCount;
            if (count < 0) count = 0;
            for (var i = 0; i < count; i++)
            {
                sb.Append(" | ");
                sb.Append(Paths[i] ?? string.Empty);
                sb.Append('=');
                sb.Append(Values[i] ?? string.Empty);
            }

            if (count < FieldCount)
            {
                sb.Append(" | +").Append((FieldCount - count).ToString(CultureInfo.InvariantCulture)).Append(" more");
            }

            return sb.ToString();
        }

        public byte[] Encode()
        {
            using (var ms = new MemoryStream(64 + Paths.Length * 24))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(Magic);
                bw.Write(CodecVersion);
                bw.Write(Frame);
                bw.Write(Hash);
                bw.Write(Paths.Length);
                for (var i = 0; i < Paths.Length; i++)
                {
                    bw.Write(Paths[i] ?? string.Empty);
                    bw.Write(Values[i] ?? string.Empty);
                }

                bw.Flush();
                return ms.ToArray();
            }
        }

        public static bool TryDecode(byte[]? data, out FrameSyncSnapshot? snapshot)
        {
            snapshot = null;
            if (data == null || data.Length < 24) return false;

            try
            {
                using (var ms = new MemoryStream(data, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    if (br.ReadInt32() != Magic) return false;
                    if (br.ReadInt32() != CodecVersion) return false;
                    var frame = br.ReadInt32();
                    var hash = br.ReadUInt32();
                    var count = br.ReadInt32();
                    if (count < 0 || count > MaxFields) return false;

                    var paths = new string[count];
                    var values = new string[count];
                    for (var i = 0; i < count; i++)
                    {
                        paths[i] = br.ReadString();
                        values[i] = br.ReadString();
                    }

                    if (ms.Position != data.Length) return false;
                    snapshot = new FrameSyncSnapshot
                    {
                        Frame = frame,
                        Hash = hash,
                        Paths = paths,
                        Values = values,
                    };
                    return true;
                }
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        /// <summary>
        /// 两份同帧快照的字段级差异：按路径 Ordinal 归并，缺失字段按 &lt;absent&gt; 输出。
        /// 返回前 maxLines 条差异文本，TotalDifferences 为完整差异数。
        /// </summary>
        public static FrameSyncSnapshotDiff Diff(FrameSyncSnapshot? server, FrameSyncSnapshot? local, int maxLines = 20)
        {
            if (server == null || local == null)
            {
                return new FrameSyncSnapshotDiff { TotalDifferences = 1, Lines = new[] { "snapshot missing" } };
            }

            var lines = new List<string>();
            var total = 0;
            var limit = maxLines < 0 ? 0 : maxLines;
            var a = 0;
            var b = 0;
            while (a < server.Paths.Length || b < local.Paths.Length)
            {
                var compare = a >= server.Paths.Length
                    ? 1
                    : b >= local.Paths.Length
                        ? -1
                        : string.CompareOrdinal(server.Paths[a], local.Paths[b]);

                if (compare == 0)
                {
                    var sv = server.Values[a] ?? string.Empty;
                    var lv = local.Values[b] ?? string.Empty;
                    if (!string.Equals(sv, lv, StringComparison.Ordinal))
                    {
                        total++;
                        if (lines.Count < limit)
                        {
                            lines.Add((server.Paths[a] ?? string.Empty) + ": server=" + Truncate(sv, 120) + " local=" + Truncate(lv, 120));
                        }
                    }

                    a++;
                    b++;
                }
                else if (compare < 0)
                {
                    total++;
                    if (lines.Count < limit)
                    {
                        lines.Add((server.Paths[a] ?? string.Empty) + ": server=" + Truncate(server.Values[a] ?? string.Empty, 120) + " local=<absent>");
                    }

                    a++;
                }
                else
                {
                    total++;
                    if (lines.Count < limit)
                    {
                        lines.Add((local.Paths[b] ?? string.Empty) + ": server=<absent> local=" + Truncate(local.Values[b] ?? string.Empty, 120));
                    }

                    b++;
                }
            }

            return new FrameSyncSnapshotDiff
            {
                TotalDifferences = total,
                Lines = lines.ToArray(),
            };
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength) return value ?? string.Empty;
            return value.Substring(0, maxLength) + "...";
        }
    }

    /// <summary>两份快照的字段级差异摘要（日志内联格式）。</summary>
    [Serializable]
    public sealed class FrameSyncSnapshotDiff
    {
        public int TotalDifferences;
        public string[] Lines = Array.Empty<string>();

        public bool Any => TotalDifferences > 0;

        public string ToInlineSummary(int maxChars = 2000)
        {
            if (Lines.Length == 0) return "no-diff";
            var sb = new StringBuilder();
            for (var i = 0; i < Lines.Length; i++)
            {
                if (i > 0) sb.Append(" ; ");
                sb.Append(Lines[i]);
                if (maxChars > 0 && sb.Length >= maxChars) break;
            }

            if (maxChars > 0 && sb.Length > maxChars) sb.Length = maxChars;
            return sb.ToString();
        }
    }

    /// <summary>
    /// 固定容量快照环形缓存：按固定帧间隔保存 <see cref="FrameSyncSnapshot"/>，用于 desync 时按帧回查。
    /// 只有单线程 driver 访问，不加锁。
    /// </summary>
    public sealed class FrameSyncSnapshotRing
    {
        private readonly List<FrameSyncSnapshot> _items = new List<FrameSyncSnapshot>();

        public int Capacity { get; }
        public int Count => _items.Count;

        public FrameSyncSnapshotRing(int capacity = 256)
        {
            Capacity = capacity < 1 ? 1 : capacity;
        }

        public void Reset()
        {
            _items.Clear();
        }

        public void Record(FrameSyncSnapshot snapshot)
        {
            if (snapshot == null) return;
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Frame == snapshot.Frame)
                {
                    _items[i] = snapshot;
                    return;
                }
            }

            _items.Add(snapshot);
            while (_items.Count > Capacity) _items.RemoveAt(0);
        }

        public bool TryGet(int frame, out FrameSyncSnapshot? snapshot)
        {
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Frame == frame)
                {
                    snapshot = _items[i];
                    return true;
                }
            }

            snapshot = null;
            return false;
        }

        public FrameSyncSnapshot? Latest => _items.Count > 0 ? _items[_items.Count - 1] : null;
    }

    /// <summary>
    /// 通用帧同步检查点信封：frame + 确定性状态哈希 + 业务载荷。
    /// 业务载荷可以是完整状态序列化，也可以是重放所需种子（StartPayload）；由业务 CaptureState/LoadState 决定语义。
    /// </summary>
    public static class FrameSyncCheckpointCodec
    {
        private const int Magic = 0x43504342; // "BCPC"
        public const int Version = 1;

        public static byte[] Encode(int frame, uint hash, byte[]? payload)
        {
            var data = payload ?? Array.Empty<byte>();
            using (var ms = new MemoryStream(20 + data.Length))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(frame);
                bw.Write(hash);
                bw.Write(data.Length);
                if (data.Length > 0) bw.Write(data);
                bw.Flush();
                return ms.ToArray();
            }
        }

        public static bool TryDecode(byte[]? data, out int frame, out uint hash, out byte[] payload)
        {
            frame = 0;
            hash = 0u;
            payload = Array.Empty<byte>();
            if (data == null || data.Length < 20) return false;

            try
            {
                using (var ms = new MemoryStream(data, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    if (br.ReadInt32() != Magic) return false;
                    if (br.ReadInt32() != Version) return false;
                    frame = br.ReadInt32();
                    hash = br.ReadUInt32();
                    var length = br.ReadInt32();
                    if (length < 0 || length != data.Length - 20) return false;
                    if (length > 0) payload = br.ReadBytes(length);
                    return true;
                }
            }
            catch (Exception)
            {
                frame = 0;
                hash = 0u;
                payload = Array.Empty<byte>();
                return false;
            }
        }
    }
}
