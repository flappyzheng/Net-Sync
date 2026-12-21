#nullable enable
using System;
using System.Collections.Generic;

namespace NetSync.FrameSync
{
    /// <summary>
    /// 帧同步通道（纯 C#，无 UnityEngine 依赖）。
    ///
    /// - 服务端（Server / Host）：只做定序/定帧/转发/帧日志/检查点缓存/重连响应，不运行任何模拟逻辑；
    /// - 客户端（Client / Host 本地）：通过 Tick 推进逻辑帧，OnLocalFrameAdvanced 回调里由业务同步 Step。
    ///
    /// 帧执行契约（§4.4）：
    /// - LocalFrame = 已完成的 Step 次数 = 下一待执行帧号；当前状态 S(LocalFrame)；
    /// - 执行帧 F（F == LocalFrame）：投递输入 → 触发 OnLocalFrameAdvanced(F) → 回调返回后 LocalFrame = F + 1；
    /// - 业务在回调里读 LocalFrame 仍是旧值 F。
    /// </summary>
    public sealed class FrameSyncChannel<TInput> : IDisposable, IFrameSyncChannelSink, IFrameSyncChannel
        where TInput : class, new()
    {
        private sealed class SlotState
        {
            public int Slot;
            public string? PlayerKey;
            public int ConnectionId = -1;
            public bool Assigned;
            public bool StartSent;
            public int LastReportedFrame = -1;
            public int ReportedHashFrame = -1;
            public uint ReportedHash;
        }

        private struct PendingInput
        {
            public TInput Input;
            public bool HasTarget;
            public int TargetFrame;
        }

        private readonly FrameSyncOptions _options;
        private readonly FrameSyncLog _log;
        private readonly SlotState[] _slots;
        private readonly Dictionary<int, int> _connToSlot = new Dictionary<int, int>();
        private readonly Dictionary<string, int> _keyToSlot = new Dictionary<string, int>();
        private readonly Dictionary<int, List<FrameInput>> _pendingByFrame = new Dictionary<int, List<FrameInput>>();
        private readonly HashSet<string> _reportedMismatches = new HashSet<string>();

        private readonly Dictionary<int, FrameBundle> _pendingBundles = new Dictionary<int, FrameBundle>();
        private readonly Dictionary<int, FrameBundle> _deltaBundles = new Dictionary<int, FrameBundle>();
        private readonly SortedDictionary<int, FrameInput> _relayBuffer = new SortedDictionary<int, FrameInput>();
        private readonly Queue<PendingInput> _pendingClientInputs = new Queue<PendingInput>();
        private readonly byte[]?[] _lastClosedPayloads;

        // Lockstep 输入预测/回滚（PredictionFrames > 0 时启用）
        private int _authorityLocalFrame;
        private readonly Dictionary<int, FrameBundle> _predictedHistory = new Dictionary<int, FrameBundle>();
        private readonly SortedDictionary<int, byte[]> _rollbackSnapshots = new SortedDictionary<int, byte[]>();
        private readonly Dictionary<int, byte[]> _ownInputByFrame = new Dictionary<int, byte[]>();
        private readonly byte[]?[] _lastAuthorityInputs;
        private bool _isRollingBack;
        private bool _predictionHookWarned;

        // 回放（StartReplay 后进入，不走网络/心跳/检查点）
        private FrameSyncReplay? _replay;
        private readonly Dictionary<int, FrameBundle> _replayBundles = new Dictionary<int, FrameBundle>();
        private readonly SortedDictionary<int, byte[]> _replaySnapshots = new SortedDictionary<int, byte[]>();

        private NetWorld _world;
        private readonly object _rpcTarget;
        private readonly FrameSyncRpcEndpoint? _endpoint;
        private readonly bool _ownsEndpoint;

        private FrameSyncPhase _phase = FrameSyncPhase.Idle;
        private bool _started;
        private byte[] _startPayload = FrameSyncRpc.EmptyBytes;
        private int _startFrame;
        private int _finalFrame = -1;

        // 服务端
        private int _nextSeq;
        private int _highestClosedFrame = -1;
        private int _relayServerFrame;
        private double _serverAccumMs;
        private double _closeWaitMs;
        private double _serverElapsedMs;
        private int _serverFramesSinceTimeAdjust;
        private long _droppedInputs;
        private long _droppedPayloadTooLarge;

        // 客户端
        private int _localFrame;
        private int _selfSlot = -1;
        private int _clientServerFrame;
        private double _accumMs;
        private double _adjustedTickMs;
        private double _resumeElapsedMs;
        private bool _frozen;
        private bool _isCatchingUp;
        private bool _matchStarted;
        private bool _hasLocalState;
        private bool _resumeActive;
        private bool _awaitingResumeResponse;
        private bool _pendingResumeSend;
        private bool _expectFullRestart;
        private FrameSyncResumeMode _resumeMode;
        private int _resumeFromFrame;
        private int _resumeToFrame;
        private int _nextRelaySeq = 1;
        private int _lastResumeFromFrame = -1;
        private int _lastResumeToFrame = -1;
        private FrameSyncResumeMode _lastResumeMode;

        // ---------------- 业务钩子 ----------------

        /// <summary>捕获当前 LocalFrame 状态；返回 null=不支持检查点。</summary>
        public Func<int, byte[]?>? CaptureState;

        /// <summary>恢复到指定帧状态（不得调用 Step；调用方负责随后继续追帧）。</summary>
        public Action<int, byte[]>? LoadState;

        /// <summary>业务确定性状态哈希；null 则跳过 checksum 计算。</summary>
        public Func<uint>? ComputeStateHash;

        /// <summary>输入编码；null 用 NetSerializer。</summary>
        public Func<TInput, byte[]>? EncodeInput;

        /// <summary>输入解码；null 用 NetSerializer。</summary>
        public Func<byte[], TInput>? DecodeInput;

        /// <summary>connectionId → 业务唯一身份（重连锁定槽位）；null 用 connectionId 本身。</summary>
        public Func<int, string?>? ResolvePlayerKey;

        // ---------------- 事件 ----------------

        public event Action<int, byte[], int>? OnMatchStart;

        public event Action<FrameBundle>? OnFrameBundle;

        public event Action<FrameInput>? OnRelayInput;

        public event Action<int>? OnLocalFrameAdvanced;

        public event Action<FrameSyncPhase>? OnPhaseChanged;

        /// <summary>(frame, slotA, slotB, hashA, hashB) 仅通知，不做策略决策。</summary>
        public event Action<int, int, int, uint, uint>? OnChecksumMismatch;

        public event Action<int>? OnResyncExhausted;

        /// <summary>预测回滚发生时触发，参数=回滚到的权威帧号（业务应据此刷新表现；随后会重新触发 OnFrameBundle / OnLocalFrameAdvanced 重放该帧及之后的预测帧）。</summary>
        public event Action<int>? OnRollback;

        // ---------------- 构造 / 生命周期 ----------------

        public FrameSyncChannel(NetWorld world, FrameSyncOptions options)
            : this(world, options, null)
        {
        }

        /// <summary>
        /// rpcTarget 非空时由外部对象（如 Unity FrameSyncBehaviour）承载保留 RPC 方法；
        /// 为空时框架自动创建并注册纯 C# 的 FrameSyncRpcEndpoint。
        /// </summary>
        public FrameSyncChannel(NetWorld world, FrameSyncOptions options, object? rpcTarget)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            _options = options.Normalize();
            _options.Validate();
            _adjustedTickMs = _options.TickMs;
            _lastClosedPayloads = new byte[]?[_options.MaxPlayers];
            _lastAuthorityInputs = new byte[]?[_options.MaxPlayers];
            _log = new FrameSyncLog(_options.LogRetentionFrames, _options.Policy == FrameSyncPolicy.Lockstep);

            _slots = new SlotState[_options.MaxPlayers];
            for (var i = 0; i < _slots.Length; i++) _slots[i] = new SlotState { Slot = i };

            if (rpcTarget == null)
            {
                _endpoint = new FrameSyncRpcEndpoint(this);
                _rpcTarget = _endpoint;
                _ownsEndpoint = true;
            }
            else
            {
                _rpcTarget = rpcTarget;
                _ownsEndpoint = false;
                if (rpcTarget is IFrameSyncBehaviourHost host) host.AttachSink(this);
            }

            _world = world;
            AttachWorld(world);
        }

        private void AttachWorld(NetWorld world)
        {
            if (_ownsEndpoint) RegisterEndpoint(world);
            world.ClientConnected += HandleWorldClientConnected;
            world.ClientDisconnected += HandleWorldClientDisconnected;
            world.OnClientDisconnected += HandleWorldClientDisconnectedLocal;

            if (world.IsServer)
            {
                // 通道创建前已存在的连接（如 StartLocal / StartHost 的本地连接 0）
                var ids = new List<int>();
                foreach (var conn in world.Connections) ids.Add(conn.Id);
                for (var i = 0; i < ids.Count; i++) BindConnection(ids[i]);
            }
        }

        private void DetachWorld(NetWorld world)
        {
            world.ClientConnected -= HandleWorldClientConnected;
            world.ClientDisconnected -= HandleWorldClientDisconnected;
            world.OnClientDisconnected -= HandleWorldClientDisconnectedLocal;
        }

        private void RegisterEndpoint(NetWorld world)
        {
            if (_endpoint == null) return;
            if (world.Objects.ContainsKey(FrameSyncRpc.HostNetId)) return;
            world.RegisterSceneObject(FrameSyncRpc.HostNetId, new object[] { _endpoint });
        }

        /// <summary>重连时 NetSync 会重建 NetWorld；切换引用并保留客户端 LocalFrame/状态/phase。</summary>
        public void RebindWorld(NetWorld world)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (ReferenceEquals(world, _world)) return;
            DetachWorld(_world);
            _world = world;
            AttachWorld(world);
        }

        public void Dispose()
        {
            if (_world != null) DetachWorld(_world);
        }

        // ---------------- 只读属性 ----------------

        public int LocalFrame => _localFrame;

        public int ServerFrame
        {
            get
            {
                if (_world != null && _world.IsServer)
                {
                    return _options.Policy == FrameSyncPolicy.Lockstep ? _highestClosedFrame : _relayServerFrame;
                }

                return _clientServerFrame;
            }
        }

        public bool IsCatchingUp => _isCatchingUp;

        public FrameSyncPhase Phase => _phase;

        public FrameSyncOptions Options => _options;

        /// <summary>最近一次 ResumeResponse 解析结果（调试/日志用）。</summary>
        public int LastResumeFromFrame => _lastResumeFromFrame;

        public int LastResumeToFrame => _lastResumeToFrame;

        public FrameSyncResumeMode LastResumeMode => _lastResumeMode;

        public long DroppedInputs => _droppedInputs;

        public long DroppedPayloadTooLarge => _droppedPayloadTooLarge;

        /// <summary>当前生效的客户端帧间隔（毫秒；时间对齐调整后可能落在 TickMs 的 0.8x~1.33x 之间）。</summary>
        public double CurrentTickIntervalMs => _adjustedTickMs;

        /// <summary>客户端已确认（收到权威 bundle）的最大 LocalFrame 目标（下一待执行帧号）。</summary>
        public int AuthorityLocalFrame => _authorityLocalFrame;

        /// <summary>是否正在回滚重放预测帧（业务可跳过渲染/特效）。</summary>
        public bool IsRollingBack => _isRollingBack;

        /// <summary>预测回滚是否实际可用（Lockstep + PredictionFrames&gt;0 + 业务提供 CaptureState/LoadState）。</summary>
        public bool IsPredictionActive => _options.PredictionFrames > 0
                                          && _options.Policy == FrameSyncPolicy.Lockstep
                                          && _replay == null
                                          && CaptureState != null
                                          && LoadState != null;

        /// <summary>是否处于回放模式（StartReplay 后）。</summary>
        public bool IsReplay => _replay != null;

        /// <summary>当前回放的最后一帧（-1 表示无）。</summary>
        public int ReplayEndFrame => _replay != null ? _replay.EndFrame : -1;

        // ---------------- 服务端 API ----------------

        public void StartMatch(int startFrame, byte[] startPayload)
        {
            if (_world == null || !_world.IsServer)
            {
                NetLog.Warning("[FrameSync] StartMatch 只能在服务器 / Host 调用");
                return;
            }

            if (startFrame < 0) startFrame = 0;
            _startPayload = CopyBytes(startPayload);
            _startFrame = startFrame;
            _started = true;
            _nextSeq = 0;
            _highestClosedFrame = startFrame - 1;
            _relayServerFrame = startFrame;
            _serverAccumMs = 0;
            _closeWaitMs = 0;
            _serverElapsedMs = 0;
            _serverFramesSinceTimeAdjust = 0;
            Array.Clear(_lastClosedPayloads, 0, _lastClosedPayloads.Length);
            _pendingByFrame.Clear();
            _authorityLocalFrame = startFrame;
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _ownInputByFrame.Clear();
            Array.Clear(_lastAuthorityInputs, 0, _lastAuthorityInputs.Length);
            _isRollingBack = false;
            _predictionHookWarned = false;
            _replay = null;
            _replayBundles.Clear();
            _replaySnapshots.Clear();
            _reportedMismatches.Clear();
            _log.Reset(startFrame);
            for (var i = 0; i < _slots.Length; i++)
            {
                _slots[i].StartSent = false;
                _slots[i].LastReportedFrame = -1;
                _slots[i].ReportedHashFrame = -1;
                _slots[i].ReportedHash = 0;
            }

            if (!_world.IsClient) SetPhaseAndNotify(FrameSyncPhase.Running);

            for (var i = 0; i < _slots.Length; i++)
            {
                var st = _slots[i];
                if (st.ConnectionId >= 0 && st.Assigned)
                {
                    st.StartSent = true;
                    SendFrameStart(st.ConnectionId, st.Slot);
                }
            }

            if (_phase != FrameSyncPhase.Running) SetPhaseAndNotify(FrameSyncPhase.Running);
        }

        public void Pause()
        {
            if (_world == null || !_world.IsServer) return;
            SendClientRpc(FrameSyncRpc.RpcPhaseChanged, (byte)FrameSyncPhase.Paused);
            if (_phase != FrameSyncPhase.Paused) SetPhaseAndNotify(FrameSyncPhase.Paused);
        }

        public void Resume()
        {
            if (_world == null || !_world.IsServer) return;
            SendClientRpc(FrameSyncRpc.RpcPhaseChanged, (byte)FrameSyncPhase.Running);
            if (_phase != FrameSyncPhase.Running) SetPhaseAndNotify(FrameSyncPhase.Running);
        }

        public void EndMatch(int finalFrame)
        {
            if (_world == null || !_world.IsServer) return;
            _finalFrame = finalFrame;
            SendClientRpc(FrameSyncRpc.RpcPhaseChanged, (byte)FrameSyncPhase.Ended);
            if (_phase != FrameSyncPhase.Ended) SetPhaseAndNotify(FrameSyncPhase.Ended);
        }

        /// <summary>
        /// 服务端一局结束并上报完成后复位通道，允许同一进程直接承接下一局：
        /// 清空槽位绑定、帧日志、输入缓冲与阶段状态，回到 Idle。调用前应先断开旧对局客户端连接。
        /// </summary>
        public void ResetForNewMatch()
        {
            if (_world == null || !_world.IsServer) return;

            _started = false;
            _startFrame = 0;
            _finalFrame = -1;
            _startPayload = Array.Empty<byte>();
            _nextSeq = 0;
            _highestClosedFrame = -1;
            _relayServerFrame = 0;
            _serverAccumMs = 0;
            _closeWaitMs = 0;
            _serverElapsedMs = 0;
            _serverFramesSinceTimeAdjust = 0;
            Array.Clear(_lastClosedPayloads, 0, _lastClosedPayloads.Length);
            _droppedInputs = 0;
            _droppedPayloadTooLarge = 0;
            _authorityLocalFrame = 0;
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _ownInputByFrame.Clear();
            Array.Clear(_lastAuthorityInputs, 0, _lastAuthorityInputs.Length);
            _isRollingBack = false;
            _predictionHookWarned = false;
            _replay = null;
            _replayBundles.Clear();
            _replaySnapshots.Clear();
            _pendingByFrame.Clear();
            _reportedMismatches.Clear();
            _pendingBundles.Clear();
            _deltaBundles.Clear();
            _relayBuffer.Clear();
            _pendingClientInputs.Clear();
            _connToSlot.Clear();
            _keyToSlot.Clear();

            for (var i = 0; i < _slots.Length; i++)
            {
                var st = _slots[i];
                st.PlayerKey = null;
                st.ConnectionId = -1;
                st.Assigned = false;
                st.StartSent = false;
                st.LastReportedFrame = -1;
                st.ReportedHashFrame = -1;
                st.ReportedHash = 0;
            }

            _log.Reset(0);
            SetPhaseAndNotify(FrameSyncPhase.Idle);
        }

        public void RequestCheckpoint(int connectionId, int frame)
        {
            if (_world == null || !_world.IsServer) return;
            if (!_connToSlot.ContainsKey(connectionId)) return;
            SendTargetRpc(connectionId, FrameSyncRpc.RpcRequestCheckpoint, frame);
        }

        public void RequestResync(int slot, int frame)
        {
            if (_world == null || !_world.IsServer) return;
            if (slot < 0 || slot >= _slots.Length) return;
            var st = _slots[slot];
            if (st.ConnectionId < 0) return;
            SendTargetRpc(st.ConnectionId, FrameSyncRpc.RpcResyncRequired, frame);
        }

        public FrameBundle[] GetFrameLogSnapshot(int fromFrame, int toFrame)
        {
            return _log.BuildBundles(fromFrame, toFrame);
        }

        public byte[]? GetStartPayload()
        {
            if (!_started) return null;
            return CopyBytes(_startPayload);
        }

        public bool TryGetCheckpoint(int frame, out byte[] state)
        {
            return _log.TryGetCheckpoint(frame, out state);
        }

        // ---------------- 录像导出 / 回放 ----------------

        /// <summary>
        /// 服务端导出录像：StartPayload + StartFrame..endFrame 的全部帧输入 + 快照。
        /// endFrame&lt;0 时默认取当前已关闭的最后一帧；snapshots 为空时使用服务端缓存的检查点（最多 2 个）。
        /// </summary>
        public FrameSyncReplay? CreateReplay(int endFrame = -1, IReadOnlyList<FrameSyncReplaySnapshot>? snapshots = null)
        {
            if (_world == null || !_world.IsServer)
            {
                NetLog.Warning("[FrameSync] CreateReplay 只能在服务器 / Host 调用");
                return null;
            }

            if (!_started) return null;

            if (endFrame < 0)
            {
                endFrame = _options.Policy == FrameSyncPolicy.Relay ? _relayServerFrame - 1 : _highestClosedFrame;
            }

            if (endFrame < _startFrame) endFrame = _startFrame - 1;

            var replay = new FrameSyncReplay
            {
                Format = FrameSyncReplay.FormatVersion,
                Policy = _options.Policy,
                TickMs = _options.TickMs,
                StartFrame = _startFrame,
                StartPayload = CopyBytes(_startPayload),
                EndFrame = endFrame,
                Bundles = endFrame >= _startFrame ? _log.BuildBundles(_startFrame, endFrame) : Array.Empty<FrameBundle>(),
            };

            var list = new List<FrameSyncReplaySnapshot>();
            if (snapshots != null)
            {
                for (var i = 0; i < snapshots.Count; i++)
                {
                    var s = snapshots[i];
                    if (s.Frame < _startFrame || s.Frame > endFrame + 1) continue;
                    list.Add(new FrameSyncReplaySnapshot { Frame = s.Frame, State = CopyBytes(s.State) });
                }
            }
            else
            {
                var cps = _log.GetCheckpoints();
                for (var i = 0; i < cps.Count; i++)
                {
                    if (cps[i].Key < _startFrame || cps[i].Key > endFrame + 1) continue;
                    list.Add(new FrameSyncReplaySnapshot { Frame = cps[i].Key, State = CopyBytes(cps[i].Value) });
                }
            }

            list.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            replay.Snapshots = list.ToArray();
            return replay;
        }

        /// <summary>
        /// 在客户端/任意端进入回放模式：按录像 StartPayload 触发 OnMatchStart 初始化业务状态，之后用 StepReplay / SeekReplay 驱动。
        /// 回放期间不发送任何网络消息、不触发心跳/检查点。
        /// </summary>
        public void StartReplay(FrameSyncReplay replay)
        {
            if (replay == null) throw new ArgumentNullException(nameof(replay));
            _replay = replay;
            _replayBundles.Clear();
            _replaySnapshots.Clear();
            var bundles = replay.Bundles ?? Array.Empty<FrameBundle>();
            for (var i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                if (b.Frame < replay.StartFrame || b.Frame > replay.EndFrame) continue;
                _replayBundles[b.Frame] = b;
            }

            var snaps = replay.Snapshots ?? Array.Empty<FrameSyncReplaySnapshot>();
            for (var i = 0; i < snaps.Length; i++)
            {
                if (snaps[i].Frame < replay.StartFrame || snaps[i].Frame > replay.EndFrame + 1) continue;
                _replaySnapshots[snaps[i].Frame] = CopyBytes(snaps[i].State);
            }

            _startFrame = replay.StartFrame;
            _startPayload = CopyBytes(replay.StartPayload);
            _localFrame = replay.StartFrame;
            _clientServerFrame = replay.StartFrame;
            _authorityLocalFrame = replay.StartFrame;
            _matchStarted = true;
            _hasLocalState = true;
            _frozen = false;
            _isCatchingUp = false;
            _isRollingBack = false;
            _resumeActive = false;
            _awaitingResumeResponse = false;
            _pendingResumeSend = false;
            _accumMs = 0;
            _adjustedTickMs = replay.TickMs > 0 ? replay.TickMs : _options.TickMs;
            _pendingBundles.Clear();
            _deltaBundles.Clear();
            _relayBuffer.Clear();
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _nextRelaySeq = 1;

            SetPhaseAndNotify(FrameSyncPhase.Running);
            OnMatchStart?.Invoke(replay.StartFrame, CopyBytes(replay.StartPayload), -1);
        }

        /// <summary>回放下一个逻辑帧（交付该帧输入 → OnLocalFrameAdvanced）；已到末尾返回 false。</summary>
        public bool StepReplay()
        {
            var replay = _replay;
            if (replay == null) return false;
            if (_localFrame > replay.EndFrame) return false;
            var frame = _localFrame;
            FrameBundle bundle;
            if (!_replayBundles.TryGetValue(frame, out bundle))
            {
                bundle = new FrameBundle { Frame = frame, Inputs = Array.Empty<FrameInput>() };
            }

            if (replay.Policy == FrameSyncPolicy.Lockstep)
            {
                OnFrameBundle?.Invoke(bundle);
            }
            else
            {
                DeliverReplayRelayInputs(bundle);
            }

            OnLocalFrameAdvanced?.Invoke(frame);
            _localFrame = frame + 1;
            return true;
        }

        /// <summary>
        /// 回放跳转到目标 LocalFrame（状态 S(target) 对应 LocalFrame=target）。
        /// 向前：逐帧重放；向后：必须存在 Frame &lt;= target 的快照且业务提供 LoadState，否则返回 false。
        /// </summary>
        public bool SeekReplay(int targetFrame)
        {
            var replay = _replay;
            if (replay == null) return false;
            if (targetFrame < replay.StartFrame || targetFrame > replay.EndFrame + 1) return false;
            if (targetFrame == _localFrame) return true;

            if (targetFrame > _localFrame)
            {
                while (_localFrame < targetFrame)
                {
                    if (!StepReplay()) return false;
                }

                return true;
            }

            // 向后跳：找 <= target 的最近快照
            var snapshotFrame = -1;
            byte[]? snapshotState = null;
            foreach (var kv in _replaySnapshots)
            {
                if (kv.Key > targetFrame) break;
                snapshotFrame = kv.Key;
                snapshotState = kv.Value;
            }

            if (snapshotFrame < 0 || snapshotState == null || LoadState == null) return false;
            _localFrame = snapshotFrame;
            LoadState(snapshotFrame, CopyBytes(snapshotState));
            while (_localFrame < targetFrame)
            {
                if (!StepReplay()) return false;
            }

            return true;
        }

        /// <summary>退出回放模式。</summary>
        public void StopReplay()
        {
            if (_replay == null) return;
            _replay = null;
            _replayBundles.Clear();
            _replaySnapshots.Clear();
            _matchStarted = false;
            SetPhaseAndNotify(FrameSyncPhase.Idle);
        }

        private void DeliverReplayRelayInputs(FrameBundle bundle)
        {
            var inputs = bundle.Inputs;
            if (inputs == null || inputs.Length == 0) return;
            var ordered = new FrameInput[inputs.Length];
            Array.Copy(inputs, ordered, inputs.Length);
            Array.Sort(ordered, (a, b) => a.Seq.CompareTo(b.Seq));
            for (var i = 0; i < ordered.Length; i++)
            {
                OnRelayInput?.Invoke(ordered[i]);
            }
        }

        // ---------------- 客户端操作 ----------------

        public void Submit(TInput input)
        {
            if (input == null) return;
            if (_world == null) return;
            if (_replay != null) return;
            if (_phase != FrameSyncPhase.Running || _frozen || !CanSendCommand())
            {
                EnqueuePending(input, false, 0);
                return;
            }

            SendSubmitNow(input, false, 0);
        }

        public void SubmitForFrame(int targetFrame, TInput input)
        {
            if (input == null) return;
            if (_world == null) return;
            if (_replay != null) return;
            if (_options.Policy != FrameSyncPolicy.Lockstep)
            {
                NetLog.Warning("[FrameSync] SubmitForFrame 仅支持 Lockstep");
                return;
            }

            if (_phase != FrameSyncPhase.Running || _frozen || !CanSendCommand())
            {
                EnqueuePending(input, true, targetFrame);
                return;
            }

            if (targetFrame < _localFrame + 1)
            {
                _droppedInputs++;
                NetLog.Warning($"[FrameSync] SubmitForFrame 目标帧过旧 target={targetFrame} local={_localFrame}");
                return;
            }

            SendLockstepSubmitNow(targetFrame, input);
        }

        public void OnTransportConnected()
        {
            if (_world == null || !_world.IsClient) return;
            _frozen = false;
            _resumeElapsedMs = 0;
            _resumeActive = true;
            _awaitingResumeResponse = true;
            _deltaBundles.Clear();
            _pendingBundles.Clear();
            _pendingResumeSend = true;
            TrySendResumeRequest();
        }

        public void OnTransportDisconnected()
        {
            if (_world == null || !_world.IsClient) return;
            _frozen = true;
        }

        // ---------------- Tick ----------------

        public void Tick(float deltaSeconds)
        {
            if (_replay != null) return;
            if (_world == null) return;
            if (deltaSeconds < 0f) deltaSeconds = 0f;

            if (_world.IsServer) ServerTick(deltaSeconds);
            if (!_world.IsClient) return;

            if (_resumeActive)
            {
                TrySendResumeRequest();
                _resumeElapsedMs += deltaSeconds * 1000.0;
                if (_resumeActive && _resumeElapsedMs > _options.ResumeTimeoutMs)
                {
                    FailResume(FrameSyncAbortReason.ResumeFailed);
                }

                return;
            }

            if (_phase != FrameSyncPhase.Running || _frozen || _isCatchingUp) return;
            ClientAdvance(deltaSeconds);
        }

        private void ClientAdvance(float deltaSeconds)
        {
            if (_options.Policy == FrameSyncPolicy.Lockstep && !HasBundle(_localFrame) && !CanPredict(_localFrame)) return;

            var tickMs = _adjustedTickMs;
            _accumMs += deltaSeconds * 1000.0;
            var steps = 0;
            while (_accumMs >= tickMs && steps < _options.MaxCatchUpStepsPerTick)
            {
                if (_options.Policy == FrameSyncPolicy.Lockstep && !HasBundle(_localFrame))
                {
                    if (!CanPredict(_localFrame)) break;
                    _accumMs -= tickMs;
                    ExecutePredictedFrame(_localFrame);
                    steps++;
                    continue;
                }

                _accumMs -= tickMs;
                ExecuteFrame(_localFrame);
                steps++;
            }

            // 防积压：达到每 Tick 最大步数后仍有积压直接清零，不丢帧推进
            if (_accumMs >= tickMs) _accumMs = 0;
        }

        private bool HasBundle(int frame)
        {
            return _pendingBundles.ContainsKey(frame) || _deltaBundles.ContainsKey(frame);
        }

        private bool CanPredict(int frame)
        {
            if (!IsPredictionActive) return false;
            if (!_matchStarted || _frozen || _isCatchingUp || _resumeActive) return false;
            if (frame < _authorityLocalFrame) return false; // 已关闭帧应以权威 bundle 为准（缺失则等待补帧）
            return frame < _authorityLocalFrame + _options.PredictionFrames;
        }

        private void ExecutePredictedFrame(int frame)
        {
            // 兜底：中途才注入 CaptureState/LoadState、或此前状态未覆盖时，预测前先落一份 S(frame) 快照
            if (CaptureState != null && !_rollbackSnapshots.ContainsKey(frame))
            {
                var initial = CaptureState(frame);
                if (initial != null) _rollbackSnapshots[frame] = CopyBytes(initial);
            }

            var bundle = BuildPredictedBundle(frame);
            _predictedHistory[frame] = bundle;
            ExecuteFrameWithBundle(frame, bundle);
        }

        private void ExecuteFrame(int frame)
        {
            if (_options.Policy == FrameSyncPolicy.Lockstep)
            {
                FrameBundle bundle;
                var fromAuthority = true;
                if (_deltaBundles.TryGetValue(frame, out var db)) bundle = db;
                else if (_pendingBundles.TryGetValue(frame, out var pb)) bundle = pb;
                else
                {
                    bundle = new FrameBundle { Frame = frame, Inputs = Array.Empty<FrameInput>() };
                    fromAuthority = false;
                }

                _deltaBundles.Remove(frame);
                _pendingBundles.Remove(frame);
                if (fromAuthority && IsPredictionActive) UpdateLastAuthorityInputs(bundle);
                ExecuteFrameWithBundle(frame, bundle);
                return;
            }

            if (_deltaBundles.TryGetValue(frame, out var relayBundle))
            {
                _deltaBundles.Remove(frame);
                DeliverRelayBundle(relayBundle);
            }

            ExecuteFrameCore(frame);
        }

        /// <summary>Lockstep 执行一帧：先投递输入 bundle（OnFrameBundle），再走公共 ExecuteFrameCore。</summary>
        private void ExecuteFrameWithBundle(int frame, FrameBundle bundle)
        {
            OnFrameBundle?.Invoke(bundle);
            ExecuteFrameCore(frame);
        }

        private void ExecuteFrameCore(int frame)
        {
            // step 3: 业务同步 Step（参数=刚执行完/正在执行的帧号；回调返回时状态为 S(frame+1)）
            OnLocalFrameAdvanced?.Invoke(frame);

            // step 4: 回调返回后才推进 LocalFrame
            _localFrame = frame + 1;

            // 预测模式：记录回滚快照 S(LocalFrame)（拷贝一份，避免业务复用 CaptureState 缓冲区导致历史快照被覆盖）
            if (IsPredictionActive && !_isCatchingUp && CaptureState != null)
            {
                var snap = CaptureState(_localFrame);
                if (snap != null)
                {
                    _rollbackSnapshots[_localFrame] = CopyBytes(snap);
                }
            }

            // step 5: 心跳 / checksum / checkpoint（追帧、回滚重放、未确认的预测帧不发）
            if (!_isCatchingUp && !_isRollingBack && !(IsPredictionActive && _localFrame > _authorityLocalFrame))
            {
                SendHeartbeatIfDue(_localFrame);
                TrySubmitCheckpoint(_localFrame);
            }
        }

        // ---------------- 服务端 Tick / 帧关闭 / 收发处理 ----------------

        private void ServerTick(float deltaSeconds)
        {
            if (!_started || _phase == FrameSyncPhase.Idle || _phase == FrameSyncPhase.Ended || _phase == FrameSyncPhase.Paused) return;
            var dtMs = deltaSeconds * 1000.0;

            if (_options.Policy == FrameSyncPolicy.Relay)
            {
                _serverElapsedMs += dtMs;
                _serverAccumMs += dtMs;
                if (_serverAccumMs < _options.TickMs) return;
                while (_serverAccumMs >= _options.TickMs)
                {
                    _serverAccumMs -= _options.TickMs;
                    var prev = _relayServerFrame;
                    _relayServerFrame = prev + 1;
                    _log.EnsureFrameRecorded(prev);
                    if (_options.HeartbeatIntervalFrames > 0 && _relayServerFrame % _options.HeartbeatIntervalFrames == 0)
                    {
                        SendClientRpc(FrameSyncRpc.RpcFrameHeartbeat, _relayServerFrame, _nextSeq);
                    }

                    OnServerFrameAdvanced();
                }

                return;
            }

            _serverElapsedMs += dtMs;
            _closeWaitMs += dtMs;
            TryCloseLockstepFrames();
        }

        /// <summary>
        /// 每推进一个逻辑帧调用：按 TimeAdjustIntervalFrames 周期向全体客户端下发帧时钟参考
        /// （expectedLocalFrame = 客户端在此刻理论上应完成的 LocalFrame），客户端据此微调帧间隔做时间膨胀。
        /// </summary>
        private void OnServerFrameAdvanced()
        {
            if (_options.TimeAdjustIntervalFrames <= 0 || _options.PredictionFrames > 0) return;
            _serverFramesSinceTimeAdjust++;
            if (_serverFramesSinceTimeAdjust < _options.TimeAdjustIntervalFrames) return;
            _serverFramesSinceTimeAdjust = 0;
            var expectedLocalFrame = _options.Policy == FrameSyncPolicy.Relay ? _relayServerFrame : _highestClosedFrame + 1;
            SendClientRpc(FrameSyncRpc.RpcTimeAdjust, expectedLocalFrame, (int)_serverElapsedMs);
        }

        private void TryCloseLockstepFrames()
        {
            if (!_started || _options.Policy != FrameSyncPolicy.Lockstep) return;

            while (_phase == FrameSyncPhase.Running)
            {
                var f = _highestClosedFrame + 1;
                _pendingByFrame.TryGetValue(f, out var inputs);

                var onlineCount = 0;
                var allSubmitted = true;
                for (var s = 0; s < _slots.Length; s++)
                {
                    var st = _slots[s];
                    if (!st.Assigned || st.ConnectionId < 0) continue;
                    onlineCount++;
                    if (!HasSlotInput(inputs, s)) allSubmitted = false;
                }

                if (onlineCount == 0) allSubmitted = false;
                // 关帧计时：_closeWaitMs 只统计当前队首帧自成为队首以来的等待时间（上一帧关闭时归零，
                // 提交路径立即关帧也归零），因此超时不会受更早帧的等待影响。
                var timeoutMs = (double)_options.WaitInputTimeoutFrames * _options.TickMs;
                var timeout = _closeWaitMs >= timeoutMs;
                var idle = (inputs == null || inputs.Count == 0) && _closeWaitMs >= _options.TickMs;
                if (!allSubmitted && !timeout && !idle) break;

                var bundleInputs = new List<FrameInput>(inputs != null ? inputs.Count + _slots.Length : _slots.Length);
                if (inputs != null)
                {
                    for (var i = 0; i < inputs.Count; i++) bundleInputs.Add(inputs[i]);
                }

                // 缺失输入补齐：超时始终补齐；RepeatLast 策略下任意关帧（含 idle 空帧）都沿用该槽位上一帧输入。
                var repeatLast = _options.MissingInputPolicy == FrameSyncMissingInputPolicy.RepeatLast;
                if (!allSubmitted && (timeout || repeatLast))
                {
                    for (var s = 0; s < _slots.Length; s++)
                    {
                        var st = _slots[s];
                        if (!st.Assigned || st.ConnectionId < 0) continue;
                        if (HasSlotInput(inputs, s)) continue;
                        byte[] filler = FrameSyncRpc.EmptyBytes;
                        if (repeatLast && s < _lastClosedPayloads.Length && _lastClosedPayloads[s] != null && _lastClosedPayloads[s]!.Length > 0)
                        {
                            // 历史载荷按不可变字节数组使用（只读共享，避免每帧重复拷贝产生 GC）
                            filler = _lastClosedPayloads[s]!;
                        }

                        bundleInputs.Add(new FrameInput
                        {
                            Seq = ++_nextSeq,
                            Frame = f,
                            SenderId = s,
                            Payload = filler,
                        });
                    }
                }

                bundleInputs.Sort(CompareInputs);
                _pendingByFrame.Remove(f);
                _log.RecordFrame(f, bundleInputs);
                RememberClosedInputs(bundleInputs);
                _highestClosedFrame = f;
                _closeWaitMs = 0;

                var blob = FrameSyncCodec.EncodeInputs(bundleInputs.ToArray());
                SendClientRpc(FrameSyncRpc.RpcFrameBundle, f, blob);

                if (_options.HeartbeatIntervalFrames > 0 && f % _options.HeartbeatIntervalFrames == 0)
                {
                    SendClientRpc(FrameSyncRpc.RpcFrameHeartbeat, f, _nextSeq);
                }

                OnServerFrameAdvanced();
            }
        }

        /// <summary>记录每个槽位在最近一个已关闭帧中的输入载荷（供 RepeatLast 补齐）。</summary>
        private void RememberClosedInputs(List<FrameInput> bundleInputs)
        {
            if (_options.MissingInputPolicy != FrameSyncMissingInputPolicy.RepeatLast) return;
            // 复用已有历史缓冲：载荷未变化时不分配；槽位未出现在本帧时清空
            for (var s = 0; s < _lastClosedPayloads.Length; s++)
            {
                byte[]? payload = null;
                var present = false;
                for (var i = 0; i < bundleInputs.Count; i++)
                {
                    var input = bundleInputs[i];
                    if (input.SenderId != s) continue;
                    present = true;
                    payload = input.Payload;
                    break;
                }

                if (!present)
                {
                    _lastClosedPayloads[s] = null;
                    continue;
                }

                if (payload == null || payload.Length == 0)
                {
                    _lastClosedPayloads[s] = FrameSyncRpc.EmptyBytes;
                    continue;
                }

                var existing = _lastClosedPayloads[s];
                if (existing != null && existing.Length == payload.Length && BytesEqual(existing, payload)) continue;
                _lastClosedPayloads[s] = CopyBytes(payload);
            }
        }

        private static bool HasSlotInput(List<FrameInput>? inputs, int slot)
        {
            if (inputs == null) return false;
            for (var i = 0; i < inputs.Count; i++)
            {
                if (inputs[i].SenderId == slot) return true;
            }

            return false;
        }

        private static int CompareInputs(FrameInput a, FrameInput b)
        {
            var c = a.SenderId.CompareTo(b.SenderId);
            return c != 0 ? c : a.Seq.CompareTo(b.Seq);
        }

        // ---------------- 槽位绑定 ----------------

        private void BindConnection(int connId)
        {
            if (_connToSlot.ContainsKey(connId)) return;
            var key = ResolveKey(connId);
            int slot;
            if (_keyToSlot.TryGetValue(key, out slot))
            {
                var st = _slots[slot];
                if (st.ConnectionId >= 0 && st.ConnectionId != connId)
                {
                    var old = st.ConnectionId;
                    _connToSlot.Remove(old);
                    st.ConnectionId = -1;
                    _world.DisconnectConnection(old);
                }

                st.ConnectionId = connId;
                _connToSlot[connId] = slot;
            }
            else
            {
                slot = FindFreeSlot();
                if (slot < 0)
                {
                    NetLog.Warning($"[FrameSync] 无可用槽位，连接视为观察者 conn={connId} key={key}");
                    return;
                }

                var st = _slots[slot];
                st.PlayerKey = key;
                st.Assigned = true;
                st.ConnectionId = connId;
                _keyToSlot[key] = slot;
                _connToSlot[connId] = slot;
            }

            var bound = _slots[slot];
            if (_started && _phase != FrameSyncPhase.Idle && !bound.StartSent && bound.ConnectionId >= 0)
            {
                bound.StartSent = true;
                SendFrameStart(bound.ConnectionId, bound.Slot);
            }
        }

        private void UnbindConnection(int connId)
        {
            if (!_connToSlot.TryGetValue(connId, out var slot)) return;
            _connToSlot.Remove(connId);
            var st = _slots[slot];
            if (st.ConnectionId == connId) st.ConnectionId = -1;
            if (_options.Policy == FrameSyncPolicy.Lockstep) TryCloseLockstepFrames();
        }

        private int FindFreeSlot()
        {
            for (var i = 0; i < _slots.Length; i++)
            {
                if (!_slots[i].Assigned) return i;
            }

            return -1;
        }

        private string ResolveKey(int connId)
        {
            if (ResolvePlayerKey != null)
            {
                try
                {
                    var key = ResolvePlayerKey(connId);
                    if (!string.IsNullOrEmpty(key)) return key!;
                }
                catch (Exception e)
                {
                    NetLog.Warning($"[FrameSync] ResolvePlayerKey 异常 conn={connId}: {e.Message}");
                }
            }

            return connId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private void HandleWorldClientConnected(int connId)
        {
            if (_world == null || !_world.IsServer) return;
            BindConnection(connId);
        }

        private void HandleWorldClientDisconnected(int connId)
        {
            if (_world == null || !_world.IsServer) return;
            UnbindConnection(connId);
        }

        private void HandleWorldClientDisconnectedLocal()
        {
            OnTransportDisconnected();
        }

        private void SetPhaseAndNotify(FrameSyncPhase phase)
        {
            if (_phase == phase) return;
            _phase = phase;
            if (phase == FrameSyncPhase.Paused || phase == FrameSyncPhase.Running)
            {
                _accumMs = 0;
                _adjustedTickMs = _options.TickMs;
            }

            OnPhaseChanged?.Invoke(phase);
        }

        // ---------------- 发送辅助 ----------------

        private bool CanSendCommand()
        {
            if (_world == null) return false;
            if (_world.IsServer) return true;
            return _world.IsClient && _world.IsClientReady;
        }

        private void SendCmd(string method, params object?[] args)
        {
            if (!CanSendCommand())
            {
                NetLog.Warning($"[FrameSync] 连接未就绪，丢弃 {method}");
                return;
            }

            _world.SendCommand(_rpcTarget, method, args);
        }

        private void SendClientRpc(string method, params object?[] args)
        {
            _world.SendClientRpc(_rpcTarget, method, args);
        }

        private void SendTargetRpc(int connId, string method, params object?[] args)
        {
            _world.SendTargetRpc(connId, _rpcTarget, method, args);
        }

        private void SendFrameStart(int connId, int selfSlot)
        {
            var wrapped = WrapStartPayload(_startPayload);
            SendTargetRpc(connId, FrameSyncRpc.RpcFrameStart, _startFrame, wrapped, selfSlot);
        }

        private static byte[] WrapStartPayload(byte[] payload)
        {
            var len = payload != null ? payload.Length : 0;
            var result = new byte[4 + len];
            result[0] = (byte)FrameSyncOptions.ProtocolVersion;
            result[1] = (byte)(FrameSyncOptions.ProtocolVersion >> 8);
            result[2] = (byte)(FrameSyncOptions.ProtocolVersion >> 16);
            result[3] = (byte)(FrameSyncOptions.ProtocolVersion >> 24);
            if (len > 0) Buffer.BlockCopy(payload!, 0, result, 4, len);
            return result;
        }

        private static bool TryUnwrapStartPayload(byte[]? wrapped, out byte[] payload)
        {
            if (wrapped == null || wrapped.Length < 4)
            {
                payload = FrameSyncRpc.EmptyBytes;
                return false;
            }

            var version = wrapped[0] | (wrapped[1] << 8) | (wrapped[2] << 16) | (wrapped[3] << 24);
            if (version != FrameSyncOptions.ProtocolVersion)
            {
                payload = FrameSyncRpc.EmptyBytes;
                return false;
            }

            var len = wrapped.Length - 4;
            if (len <= 0)
            {
                payload = FrameSyncRpc.EmptyBytes;
                return true;
            }

            payload = new byte[len];
            Buffer.BlockCopy(wrapped, 4, payload, 0, len);
            return true;
        }

        // ---------------- 客户端提交 ----------------

        private byte[] EncodePayload(TInput input)
        {
            if (EncodeInput != null) return EncodeInput(input) ?? FrameSyncRpc.EmptyBytes;
            var w = new NetWriter(64);
            NetSerializer.Write(w, input, typeof(TInput));
            return w.ToArray();
        }

        private TInput DecodePayload(byte[]? payload)
        {
            if (DecodeInput != null) return DecodeInput(payload ?? FrameSyncRpc.EmptyBytes);
            if (payload == null || payload.Length == 0) return new TInput();
            return (TInput)NetSerializer.Read(new NetReader(payload), typeof(TInput))!;
        }

        /// <summary>把一条输入载荷按业务解码器解成 TInput（供业务处理 OnRelayInput 时使用）。</summary>
        public TInput Decode(FrameInput input)
        {
            return DecodePayload(input.Payload);
        }

        private void EnqueuePending(TInput input, bool hasTarget, int targetFrame)
        {
            if (_pendingClientInputs.Count >= _options.MaxPendingClientInputs)
            {
                _pendingClientInputs.Dequeue();
                _droppedInputs++;
                NetLog.Warning("[FrameSync] 待发送输入队列已满，丢弃最旧输入");
            }

            _pendingClientInputs.Enqueue(new PendingInput { Input = input, HasTarget = hasTarget, TargetFrame = targetFrame });
        }

        private void FlushPendingInputs()
        {
            while (_pendingClientInputs.Count > 0)
            {
                var pending = _pendingClientInputs.Dequeue();
                if (_options.Policy == FrameSyncPolicy.Relay)
                {
                    SendSubmitNow(pending.Input, false, 0);
                }
                else
                {
                    int target;
                    if (pending.HasTarget)
                    {
                        target = pending.TargetFrame;
                        if (target < _localFrame + 1)
                        {
                            _droppedInputs++;
                            continue;
                        }
                    }
                    else
                    {
                        target = _localFrame + _options.InputDelayFrames;
                    }

                    SendLockstepSubmitNow(target, pending.Input);
                }
            }
        }

        private void SendSubmitNow(TInput input, bool hasTarget, int targetFrame)
        {
            var payload = EncodePayload(input);
            if (payload.Length > FrameSyncRpc.MaxPayloadBytes)
            {
                _droppedPayloadTooLarge++;
                NetLog.Warning($"[FrameSync] 输入载荷过大 {payload.Length}，已丢弃");
                return;
            }

            if (_options.Policy == FrameSyncPolicy.Relay)
            {
                SendCmd(FrameSyncRpc.CmdSubmitInput, payload);
            }
            else
            {
                var target = hasTarget ? targetFrame : _localFrame + _options.InputDelayFrames;
                SendCmd(FrameSyncRpc.CmdSubmitInputForFrame, target, payload);
            }
        }

        private void SendLockstepSubmitNow(int targetFrame, TInput input)
        {
            var payload = EncodePayload(input);
            if (payload.Length > FrameSyncRpc.MaxPayloadBytes)
            {
                _droppedPayloadTooLarge++;
                NetLog.Warning($"[FrameSync] 输入载荷过大 {payload.Length}，已丢弃");
                return;
            }

            if (_options.PredictionFrames > 0)
            {
                _ownInputByFrame[targetFrame] = CopyBytes(payload);
                TrimOwnInputs();
            }

            SendCmd(FrameSyncRpc.CmdSubmitInputForFrame, targetFrame, payload);
        }

        private void TrimOwnInputs()
        {
            if (_ownInputByFrame.Count == 0) return;
            List<int>? remove = null;
            foreach (var key in _ownInputByFrame.Keys)
            {
                // 已确认帧（< AuthorityLocalFrame）的输入不再需要；未确认/预测中的帧必须保留，回滚重预测要用自己的输入
                if (key >= _authorityLocalFrame) continue;
                if (remove == null) remove = new List<int>();
                remove.Add(key);
            }

            if (remove == null) return;
            for (var i = 0; i < remove.Count; i++) _ownInputByFrame.Remove(remove[i]);
        }

        // ---------------- 心跳 / 检查点 ----------------

        private void SendHeartbeatIfDue(int localFrame)
        {
            var heartbeatDue = _options.HeartbeatIntervalFrames > 0 && localFrame % _options.HeartbeatIntervalFrames == 0;
            var checksumDue = _options.ChecksumIntervalFrames > 0 && ComputeStateHash != null && localFrame % _options.ChecksumIntervalFrames == 0;
            if (!heartbeatDue && !checksumDue) return;
            if (!CanSendCommand()) return;
            uint hash = 0;
            if (checksumDue && ComputeStateHash != null) hash = ComputeStateHash();
            SendCmd(FrameSyncRpc.CmdFrameHeartbeat, localFrame, hash);
        }

        private void SendHeartbeatNow()
        {
            if (_world == null || !_world.IsClient || !CanSendCommand()) return;
            uint hash = 0;
            if (ComputeStateHash != null) hash = ComputeStateHash();
            SendCmd(FrameSyncRpc.CmdFrameHeartbeat, _localFrame, hash);
        }

        private void TrySubmitCheckpoint(int localFrame)
        {
            if (CaptureState == null || _options.CheckpointIntervalFrames <= 0) return;
            if (localFrame % _options.CheckpointIntervalFrames != 0) return;
            if (!CanSendCommand()) return;
            var state = CaptureState(localFrame);
            if (state == null) return;
            SendCmd(FrameSyncRpc.CmdSubmitCheckpoint, localFrame, state);
        }

        // ---------------- 回调入口：客户端 → 服务端 ----------------

        void IFrameSyncChannelSink.HandleCmdSubmitInput(int senderConnId, byte[] payload)
        {
            if (_world == null || !_world.IsServer) return;
            if (!_started || _phase != FrameSyncPhase.Running) return;
            if (!_connToSlot.TryGetValue(senderConnId, out var slot)) return;
            if (payload != null && payload.Length > FrameSyncRpc.MaxPayloadBytes)
            {
                _droppedPayloadTooLarge++;
                return;
            }

            if (_options.Policy != FrameSyncPolicy.Relay) return;
            var frame = _relayServerFrame;
            if (_log.GetInputCount(frame) >= _options.MaxInputsPerFrame)
            {
                _droppedInputs++;
                return;
            }

            var seq = ++_nextSeq;
            var stored = CopyBytes(payload);
            var input = new FrameInput { Seq = seq, Frame = frame, SenderId = slot, Payload = stored };
            _log.AddInput(input);
            SendClientRpc(FrameSyncRpc.RpcFrameRelay, seq, frame, slot, stored);
        }

        void IFrameSyncChannelSink.HandleCmdSubmitInputForFrame(int senderConnId, int targetFrame, byte[] payload)
        {
            if (_world == null || !_world.IsServer) return;
            if (_options.Policy != FrameSyncPolicy.Lockstep) return;
            if (!_started || _phase != FrameSyncPhase.Running) return;
            if (!_connToSlot.TryGetValue(senderConnId, out var slot)) return;
            if (payload != null && payload.Length > FrameSyncRpc.MaxPayloadBytes)
            {
                _droppedPayloadTooLarge++;
                return;
            }

            var closingFrame = _highestClosedFrame + 1;
            if (targetFrame < closingFrame || targetFrame > closingFrame + _options.InputDelayFrames + _options.WaitInputTimeoutFrames)
            {
                _droppedInputs++;
                NetLog.Warning($"[FrameSync] Lockstep 输入窗口外丢弃 target={targetFrame} closing={closingFrame} conn={senderConnId}");
                return;
            }

            if (!_pendingByFrame.TryGetValue(targetFrame, out var list))
            {
                list = new List<FrameInput>();
                _pendingByFrame[targetFrame] = list;
            }

            if (list.Count >= _options.MaxInputsPerFrame)
            {
                _droppedInputs++;
                return;
            }

            list.Add(new FrameInput
            {
                Seq = ++_nextSeq,
                Frame = targetFrame,
                SenderId = slot,
                Payload = CopyBytes(payload),
            });
            TryCloseLockstepFrames();
        }

        void IFrameSyncChannelSink.HandleCmdFrameHeartbeat(int senderConnId, int localFrame, uint stateHash)
        {
            if (_world == null || !_world.IsServer) return;
            if (!_connToSlot.TryGetValue(senderConnId, out var slot)) return;
            var st = _slots[slot];
            if (localFrame > st.LastReportedFrame) st.LastReportedFrame = localFrame;

            st.ReportedHashFrame = localFrame;
            st.ReportedHash = stateHash;
            for (var s = 0; s < _slots.Length; s++)
            {
                if (s == slot) continue;
                var other = _slots[s];
                if (other.ReportedHashFrame != localFrame) continue;
                if (other.ReportedHash == stateHash) continue;
                var slotA = Math.Min(slot, s);
                var slotB = Math.Max(slot, s);
                var hashA = slotA == slot ? stateHash : other.ReportedHash;
                var hashB = slotB == slot ? stateHash : other.ReportedHash;
                var key = localFrame + ":" + slotA + ":" + slotB + ":" + hashA + ":" + hashB;
                if (!_reportedMismatches.Add(key)) continue;
                OnChecksumMismatch?.Invoke(localFrame, slotA, slotB, hashA, hashB);
            }
        }

        void IFrameSyncChannelSink.HandleCmdSubmitCheckpoint(int senderConnId, int frame, byte[] state)
        {
            if (_world == null || !_world.IsServer) return;
            if (!_started) return;
            if (frame < _startFrame) return;
            if (!_connToSlot.ContainsKey(senderConnId)) return;
            if (state == null || state.Length > FrameSyncRpc.MaxPayloadBytes) return;
            _log.StoreCheckpoint(frame, state);
        }

        void IFrameSyncChannelSink.HandleCmdResumeRequest(int senderConnId, int lastFrame, uint stateHash, bool hasLocalState)
        {
            if (_world == null || !_world.IsServer) return;
            BindConnection(senderConnId);
            if (!_connToSlot.TryGetValue(senderConnId, out var slot))
            {
                SendMatchAbort(senderConnId, FrameSyncAbortReason.ResumeFailed);
                return;
            }

            if (!_started || _phase == FrameSyncPhase.Idle || _phase == FrameSyncPhase.Ended)
            {
                SendMatchAbort(senderConnId, FrameSyncAbortReason.ResumeFailed);
                return;
            }

            var st = _slots[slot];
            int targetFrame;
            if (_options.Policy == FrameSyncPolicy.Lockstep)
            {
                // 目标 LocalFrame = 已关闭的最大帧号 + 1（追完后客户端状态 S(HighestClosed+1)）
                targetFrame = _highestClosedFrame + 1;
            }
            else
            {
                targetFrame = _relayServerFrame;
                for (var s = 0; s < _slots.Length; s++)
                {
                    if (s == slot) continue;
                    if (_slots[s].LastReportedFrame > targetFrame) targetFrame = _slots[s].LastReportedFrame;
                }
            }

            if (targetFrame < _startFrame) targetFrame = _startFrame;

            // 客户端领先（其 LocalFrame = lastFrame + 1 >= targetFrame）
            if (hasLocalState && lastFrame + 1 >= targetFrame)
            {
                var from = lastFrame + 1;
                var to = lastFrame;
                _lastResumeMode = FrameSyncResumeMode.Delta;
                _lastResumeFromFrame = from;
                _lastResumeToFrame = to;
                NetLog.Info($"[FrameSync] resume delta from={from} to={to} (client ahead)");
                SendTargetRpc(senderConnId, FrameSyncRpc.RpcResumeResponse, (byte)FrameSyncResumeMode.Delta, from, to, 0, FrameSyncRpc.EmptyBytes);
                if (lastFrame > st.LastReportedFrame) st.LastReportedFrame = lastFrame;
                return;
            }

            // Delta：从本地已有状态续追
            if (hasLocalState && lastFrame >= 0 && _log.LogCovers(lastFrame + 1, targetFrame - 1))
            {
                var from = lastFrame + 1;
                var to = targetFrame;
                _lastResumeMode = FrameSyncResumeMode.Delta;
                _lastResumeFromFrame = from;
                _lastResumeToFrame = to;
                NetLog.Info($"[FrameSync] resume delta from={from} to={to}");
                SendTargetRpc(senderConnId, FrameSyncRpc.RpcResumeResponse, (byte)FrameSyncResumeMode.Delta, from, to, 0, FrameSyncRpc.EmptyBytes);
                SendDelta(senderConnId, from, to);
                return;
            }

            // Checkpoint：从检查点恢复后追差量
            if (_log.TryGetLatestCheckpointAtOrBefore(targetFrame, out var cpFrame, out var cpState))
            {
                _lastResumeMode = FrameSyncResumeMode.Checkpoint;
                _lastResumeFromFrame = cpFrame;
                _lastResumeToFrame = targetFrame;
                NetLog.Info($"[FrameSync] resume checkpoint frame={cpFrame} to={targetFrame}");
                SendTargetRpc(senderConnId, FrameSyncRpc.RpcResumeResponse, (byte)FrameSyncResumeMode.Checkpoint, cpFrame, targetFrame, cpFrame, cpState);
                SendDelta(senderConnId, cpFrame, targetFrame);
                return;
            }

            // Full：从 startPayload 重新初始化 + 全量帧
            _lastResumeMode = FrameSyncResumeMode.Full;
            _lastResumeFromFrame = _startFrame;
            _lastResumeToFrame = targetFrame;
            st.StartSent = true;
            NetLog.Info($"[FrameSync] resume full from={_startFrame} to={targetFrame}");
            SendTargetRpc(senderConnId, FrameSyncRpc.RpcResumeResponse, (byte)FrameSyncResumeMode.Full, _startFrame, targetFrame, -1, FrameSyncRpc.EmptyBytes);
            SendFrameStart(senderConnId, slot);
            SendDelta(senderConnId, _startFrame, targetFrame);
        }

        private void SendMatchAbort(int connId, FrameSyncAbortReason reason)
        {
            SendTargetRpc(connId, FrameSyncRpc.RpcMatchAbort, (int)reason);
        }

        private void SendDelta(int connId, int fromFrame, int toFrameExclusive)
        {
            if (fromFrame >= toFrameExclusive) return;
            var chunk = Math.Max(1, _options.MaxFramesPerMessage);
            var s = fromFrame;
            while (s < toFrameExclusive)
            {
                var e = Math.Min(toFrameExclusive, s + chunk);
                var bundles = _log.BuildBundles(s, e - 1);
                var blob = FrameSyncCodec.EncodeBundles(bundles);
                SendTargetRpc(connId, FrameSyncRpc.RpcFrameDelta, s, blob);
                s = e;
            }
        }

        // ---------------- 回调入口：服务端 → 客户端 ----------------

        void IFrameSyncChannelSink.HandleRpcFrameStart(int startFrame, byte[] startPayload, int selfSlot)
        {
            if (_world == null || !_world.IsClient) return;
            if (!TryUnwrapStartPayload(startPayload, out var payload))
            {
                NetLog.Error("[FrameSync] RpcFrameStart 协议版本不一致，拒绝开局");
                FailResume(FrameSyncAbortReason.ProtocolError);
                return;
            }

            if (!_expectFullRestart && _matchStarted && _hasLocalState)
            {
                // 重连绑定补发的重复开局：保留本地状态，等待 ResumeResponse 决定 Delta/Checkpoint/Full
                return;
            }

            var resumeRestart = _expectFullRestart;
            ApplyStart(startFrame, payload, selfSlot, resumeRestart);
            if (resumeRestart && _resumeActive)
            {
                CheckDeltaComplete();
            }
        }

        private void ApplyStart(int startFrame, byte[] payload, int selfSlot, bool resumeRestart)
        {
            _startFrame = startFrame;
            _selfSlot = selfSlot;
            _startPayload = CopyBytes(payload);
            _matchStarted = true;
            _hasLocalState = true;
            _frozen = false;
            _localFrame = startFrame;
            _clientServerFrame = startFrame;
            _accumMs = 0;
            _adjustedTickMs = _options.TickMs;
            _expectFullRestart = false;
            _authorityLocalFrame = startFrame;
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _ownInputByFrame.Clear();
            Array.Clear(_lastAuthorityInputs, 0, _lastAuthorityInputs.Length);
            _isRollingBack = false;
            _predictionHookWarned = false;
            _pendingBundles.Clear();
            _deltaBundles.Clear();
            _relayBuffer.Clear();
            _nextRelaySeq = 1;

            if (!resumeRestart)
            {
                _isCatchingUp = false;
                _resumeActive = false;
                _awaitingResumeResponse = false;
                _pendingResumeSend = false;
                _resumeElapsedMs = 0;
            }

            SetPhaseAndNotify(FrameSyncPhase.Running);
            OnMatchStart?.Invoke(startFrame, CopyBytes(payload), selfSlot);

            if (!resumeRestart)
            {
                if (_options.PredictionFrames > 0 && !IsPredictionActive && !_predictionHookWarned)
                {
                    _predictionHookWarned = true;
                    NetLog.Warning("[FrameSync] PredictionFrames>0 但未提供 CaptureState/LoadState，预测已禁用（回退等待权威 bundle）");
                }

                if (IsPredictionActive && CaptureState != null)
                {
                    var initial = CaptureState(_localFrame);
                    if (initial != null) _rollbackSnapshots[_localFrame] = CopyBytes(initial);
                }

                FlushPendingInputs();
                TrySubmitCheckpoint(_localFrame);
            }
        }

        void IFrameSyncChannelSink.HandleRpcFrameRelay(int seq, int frame, int senderId, byte[] payload)
        {
            if (_world == null || !_world.IsClient) return;
            if (seq < _nextRelaySeq) return;
            if (_relayBuffer.ContainsKey(seq)) return;
            _relayBuffer[seq] = new FrameInput
            {
                Seq = seq,
                Frame = frame,
                SenderId = senderId,
                Payload = payload ?? FrameSyncRpc.EmptyBytes,
            };

            if (!_isCatchingUp && !_resumeActive) DrainRelayBuffer();
        }

        private void DrainRelayBuffer()
        {
            while (_relayBuffer.TryGetValue(_nextRelaySeq, out var input))
            {
                _relayBuffer.Remove(_nextRelaySeq);
                _nextRelaySeq++;
                OnRelayInput?.Invoke(input);
            }
        }

        private void DeliverRelayBundle(FrameBundle bundle)
        {
            var inputs = bundle.Inputs;
            if (inputs == null) return;
            for (var i = 0; i < inputs.Length; i++)
            {
                var input = inputs[i];
                if (input.Seq < _nextRelaySeq) continue;
                if (!_relayBuffer.ContainsKey(input.Seq)) _relayBuffer[input.Seq] = input;
            }

            DrainRelayBuffer();
        }

        void IFrameSyncChannelSink.HandleRpcFrameBundle(int frame, byte[] inputsBlob)
        {
            if (_world == null || !_world.IsClient) return;
            if (_replay != null) return;
            var inputs = FrameSyncCodec.DecodeInputs(inputsBlob, frame);
            var bundle = new FrameBundle { Frame = frame, Inputs = inputs };

            if (frame + 1 > _authorityLocalFrame) _authorityLocalFrame = frame + 1;

            if (frame < _localFrame)
            {
                // 预测模式：该帧已按预测输入执行过 → 与权威 bundle 比对，一致则确认，不一致则回滚重放
                if (IsPredictionActive && _predictedHistory.TryGetValue(frame, out var predicted))
                {
                    ConfirmOrRollback(frame, predicted, bundle);
                }

                return;
            }

            _pendingBundles[frame] = bundle;
            if (frame > _clientServerFrame) _clientServerFrame = frame;
        }

        // ---------------- 预测 / 回滚 ----------------

        private FrameBundle BuildPredictedBundle(int frame)
        {
            var inputs = new List<FrameInput>(_options.MaxPlayers);
            for (var s = 0; s < _options.MaxPlayers; s++)
            {
                byte[]? payload = s < _lastAuthorityInputs.Length ? _lastAuthorityInputs[s] : null;
                if (s == _selfSlot && _ownInputByFrame.TryGetValue(frame, out var own))
                {
                    payload = own;
                }

                if (payload == null) continue;
                // 载荷均为通道内部拷贝且按不可变使用，这里共享引用避免预测帧每槽位重复分配
                inputs.Add(new FrameInput
                {
                    Seq = 0,
                    Frame = frame,
                    SenderId = s,
                    Payload = payload,
                });
            }

            return new FrameBundle { Frame = frame, Inputs = inputs.ToArray() };
        }

        private void UpdateLastAuthorityInputs(FrameBundle authority)
        {
            if (!IsPredictionActive) return;
            var inputs = authority.Inputs;
            // 复用已有缓冲：内容未变时不重新分配，避免预测模式下每帧拷贝产生 GC
            for (var s = 0; s < _lastAuthorityInputs.Length; s++)
            {
                byte[]? incoming = null;
                var present = false;
                if (inputs != null)
                {
                    for (var i = 0; i < inputs.Length; i++)
                    {
                        if (inputs[i].SenderId != s) continue;
                        present = true;
                        incoming = inputs[i].Payload;
                        break;
                    }
                }

                if (!present)
                {
                    _lastAuthorityInputs[s] = null;
                    continue;
                }

                if (incoming == null || incoming.Length == 0)
                {
                    _lastAuthorityInputs[s] = FrameSyncRpc.EmptyBytes;
                    continue;
                }

                var existing = _lastAuthorityInputs[s];
                if (existing != null && existing.Length == incoming.Length && BytesEqual(existing, incoming)) continue;
                _lastAuthorityInputs[s] = CopyBytes(incoming);
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.Length != b.Length) return false;
            for (var i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }

            return true;
        }

        private byte[] PayloadOfSlot(FrameBundle bundle, int slot)
        {
            var inputs = bundle.Inputs;
            if (inputs != null)
            {
                for (var i = 0; i < inputs.Length; i++)
                {
                    if (inputs[i].SenderId == slot) return inputs[i].Payload ?? FrameSyncRpc.EmptyBytes;
                }
            }

            return FrameSyncRpc.EmptyBytes;
        }

        private bool InputsEquivalent(FrameBundle a, FrameBundle b)
        {
            var slots = _options.MaxPlayers;
            for (var s = 0; s < slots; s++)
            {
                var pa = PayloadOfSlot(a, s);
                var pb = PayloadOfSlot(b, s);
                if (pa.Length != pb.Length) return false;
                for (var i = 0; i < pa.Length; i++)
                {
                    if (pa[i] != pb[i]) return false;
                }
            }

            return true;
        }

        private void ConfirmOrRollback(int frame, FrameBundle predicted, FrameBundle authority)
        {
            if (InputsEquivalent(predicted, authority))
            {
                UpdateLastAuthorityInputs(authority);
                _predictedHistory.Remove(frame);
                RemoveSnapshotsUpTo(frame);
                MaybeSendConfirmedProgress();
                return;
            }

            if (LoadState == null || !_rollbackSnapshots.TryGetValue(frame, out var snapshot) || snapshot == null)
            {
                NetLog.Error($"[FrameSync] 预测不一致且缺少回滚快照 frame={frame}，无法回滚");
                _frozen = true;
                _isRollingBack = false;
                OnResyncExhausted?.Invoke((int)FrameSyncAbortReason.ResyncExhausted);
                return;
            }

            UpdateLastAuthorityInputs(authority);

            var oldLocal = _localFrame;
            _isRollingBack = true;
            try
            {
                NetLog.Info($"[FrameSync] rollback frame={frame} local={oldLocal}");
                LoadState(frame, snapshot);
                _localFrame = frame;

                // 清理被回滚区间（frame..oldLocal-1）的预测历史与快照（保留 snapshot[frame] 直到重放结束）
                var toRemove = new List<int>();
                foreach (var key in _predictedHistory.Keys)
                {
                    if (key >= frame) toRemove.Add(key);
                }

                for (var i = 0; i < toRemove.Count; i++) _predictedHistory.Remove(toRemove[i]);
                RemoveSnapshotsAbove(frame);

                OnRollback?.Invoke(frame);

                // 用权威输入重放 frame（视为已确认帧）
                ExecuteFrameWithBundle(frame, authority);

                // 重新预测 frame+1 .. oldLocal-1：其他槽位取最新权威输入，自己的输入用 _ownInputByFrame
                for (var g = frame + 1; g < oldLocal; g++)
                {
                    var b = BuildPredictedBundle(g);
                    _predictedHistory[g] = b;
                    ExecuteFrameWithBundle(g, b);
                }

                RemoveSnapshotsUpTo(frame);
            }
            finally
            {
                _isRollingBack = false;
            }

            MaybeSendConfirmedProgress();
        }

        private void MaybeSendConfirmedProgress()
        {
            if (_isCatchingUp || _isRollingBack) return;
            if (_localFrame > _authorityLocalFrame) return;
            SendHeartbeatIfDue(_localFrame);
            TrySubmitCheckpoint(_localFrame);
        }

        private void RemoveSnapshotsUpTo(int frame)
        {
            List<int>? remove = null;
            foreach (var key in _rollbackSnapshots.Keys)
            {
                if (key > frame) break;
                // 仍有未确认预测帧需要该快照（乱序权威 bundle 容错）：保留，等该帧确认/回滚后再清
                if (_predictedHistory.ContainsKey(key)) continue;
                if (remove == null) remove = new List<int>();
                remove.Add(key);
            }

            if (remove == null) return;
            for (var i = 0; i < remove.Count; i++) _rollbackSnapshots.Remove(remove[i]);
        }

        private void RemoveSnapshotsAbove(int frame)
        {
            List<int>? remove = null;
            foreach (var key in _rollbackSnapshots.Keys)
            {
                if (key <= frame) continue;
                if (remove == null) remove = new List<int>();
                remove.Add(key);
            }

            if (remove == null) return;
            for (var i = 0; i < remove.Count; i++) _rollbackSnapshots.Remove(remove[i]);
        }

        void IFrameSyncChannelSink.HandleRpcFrameHeartbeat(int serverFrame, int lastSeq)
        {
            if (_world == null || !_world.IsClient) return;
            if (serverFrame > _clientServerFrame) _clientServerFrame = serverFrame;
        }

        void IFrameSyncChannelSink.HandleRpcTimeAdjust(int expectedLocalFrame, int serverElapsedMs)
        {
            if (_world == null || !_world.IsClient) return;
            if (_replay != null) return;
            if (_options.TimeAdjustIntervalFrames <= 0) return;
            if (_options.PredictionFrames > 0) return;
            if (_phase != FrameSyncPhase.Running || _frozen || _isCatchingUp || _resumeActive) return;

            // lag > 0：客户端落后（本地帧号小于服务端理论进度）→ 缩短帧间隔追赶；lag < 0：领先 → 拉长帧间隔。
            var lag = expectedLocalFrame - _localFrame;
            var tickMs = (double)_options.TickMs;
            var window = Math.Max(1, _options.TimeAdjustIntervalFrames);
            var adjusted = tickMs - (double)lag * tickMs / window;
            var minMs = tickMs * 4.0 / 5.0;
            var maxMs = tickMs * 4.0 / 3.0;
            if (adjusted < minMs) adjusted = minMs;
            else if (adjusted > maxMs) adjusted = maxMs;
            _adjustedTickMs = adjusted;
        }

        void IFrameSyncChannelSink.HandleRpcPhaseChanged(byte phase)
        {
            if (_world == null || !_world.IsClient) return;
            var p = (FrameSyncPhase)phase;
            if (p == FrameSyncPhase.Ended)
            {
                _resumeActive = false;
                _isCatchingUp = false;
                _expectFullRestart = false;
            }

            SetPhaseAndNotify(p);
        }

        void IFrameSyncChannelSink.HandleRpcResumeResponse(byte mode, int fromFrame, int toFrame, int checkpointFrame, byte[] checkpointState)
        {
            if (_world == null || !_world.IsClient) return;
            _resumeMode = (FrameSyncResumeMode)mode;
            _resumeFromFrame = fromFrame;
            _resumeToFrame = toFrame;
            _resumeActive = true;
            _awaitingResumeResponse = false;
            _pendingResumeSend = false;
            _resumeElapsedMs = 0;
            _deltaBundles.Clear();
            _pendingBundles.Clear();

            switch (_resumeMode)
            {
                case FrameSyncResumeMode.Delta:
                    _frozen = false;
                    _expectFullRestart = false;
                    if (_localFrame >= toFrame)
                    {
                        CompleteResume();
                        return;
                    }

                    if (fromFrame > _localFrame + 1)
                    {
                        FailResume(FrameSyncAbortReason.ResyncExhausted);
                        return;
                    }

                    _isCatchingUp = true;
                    break;

                case FrameSyncResumeMode.Checkpoint:
                    _frozen = false;
                    _expectFullRestart = false;
                    _isCatchingUp = true;
                    if (LoadState != null && checkpointState != null) LoadState(checkpointFrame, checkpointState);
                    _localFrame = checkpointFrame;
                    _matchStarted = true;
                    _hasLocalState = true;
                    _clientServerFrame = checkpointFrame;
                    if (_localFrame >= toFrame)
                    {
                        CompleteResume();
                        return;
                    }

                    break;

                case FrameSyncResumeMode.Full:
                    _frozen = false;
                    _expectFullRestart = true;
                    _isCatchingUp = true;
                    break;
            }
        }

        void IFrameSyncChannelSink.HandleRpcFrameDelta(int startFrame, byte[] bundlesBlob)
        {
            if (_world == null || !_world.IsClient) return;
            var bundles = FrameSyncCodec.DecodeBundles(bundlesBlob);
            if (_resumeActive)
            {
                for (var i = 0; i < bundles.Length; i++) _deltaBundles[bundles[i].Frame] = bundles[i];
                CheckDeltaComplete();
                return;
            }

            // 非恢复期间的批量帧（业务/重同步容错）：Lockstep 暂存，Relay 直接按序投递
            for (var i = 0; i < bundles.Length; i++)
            {
                var b = bundles[i];
                if (_options.Policy == FrameSyncPolicy.Lockstep)
                {
                    if (b.Frame + 1 > _authorityLocalFrame) _authorityLocalFrame = b.Frame + 1;
                    if (b.Frame < _localFrame)
                    {
                        if (IsPredictionActive && _predictedHistory.TryGetValue(b.Frame, out var predicted))
                        {
                            ConfirmOrRollback(b.Frame, predicted, b);
                        }
                    }
                    else
                    {
                        _pendingBundles[b.Frame] = b;
                    }
                }
                else
                {
                    DeliverRelayBundle(b);
                }
            }
        }

        void IFrameSyncChannelSink.HandleRpcRequestCheckpoint(int frame)
        {
            if (_world == null || !_world.IsClient) return;
            if (CaptureState == null) return;
            var state = CaptureState(frame);
            if (state == null) return;
            if (!CanSendCommand()) return;
            SendCmd(FrameSyncRpc.CmdSubmitCheckpoint, frame, state);
        }

        void IFrameSyncChannelSink.HandleRpcResyncRequired(int fromFrame)
        {
            if (_world == null || !_world.IsClient) return;
            _hasLocalState = false;
            _matchStarted = false;
            _frozen = false;
            _isCatchingUp = false;
            _expectFullRestart = false;
            _isRollingBack = false;
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _resumeActive = true;
            _awaitingResumeResponse = true;
            _resumeElapsedMs = 0;
            _deltaBundles.Clear();
            _pendingBundles.Clear();
            NetLog.Info($"[FrameSync] resync required from={fromFrame}，请求 Checkpoint/Full");
            SendCmd(FrameSyncRpc.CmdResumeRequest, fromFrame, 0u, false);
        }

        void IFrameSyncChannelSink.HandleRpcMatchAbort(int reason)
        {
            if (_world == null || !_world.IsClient) return;
            FailResume((FrameSyncAbortReason)reason);
        }

        // ---------------- 追帧 / Resume ----------------

        private void TrySendResumeRequest()
        {
            if (!_pendingResumeSend) return;
            if (!CanSendCommand()) return;
            _pendingResumeSend = false;
            var lastFrame = _localFrame - 1;
            uint hash = 0;
            if (ComputeStateHash != null) hash = ComputeStateHash();
            NetLog.Info($"[FrameSync] resume req lastFrame={lastFrame} hasLocalState={_hasLocalState} localFrame={_localFrame}");
            SendCmd(FrameSyncRpc.CmdResumeRequest, lastFrame, hash, _hasLocalState);
        }

        private void CheckDeltaComplete()
        {
            if (!_resumeActive) return;
            if (_awaitingResumeResponse) return;
            if (_resumeMode == FrameSyncResumeMode.Full && _expectFullRestart) return;
            if (_localFrame >= _resumeToFrame)
            {
                CompleteResume();
                return;
            }

            for (var f = _localFrame; f < _resumeToFrame; f++)
            {
                if (_deltaBundles.ContainsKey(f)) continue;
                if (_options.Policy == FrameSyncPolicy.Lockstep && _pendingBundles.ContainsKey(f)) continue;
                return;
            }

            RunCatchUp();
        }

        private void RunCatchUp()
        {
            _isCatchingUp = true;
            var to = _resumeToFrame;
            var hasLastLockstepBundle = false;
            FrameBundle lastLockstepBundle = default;
            while (_localFrame < to)
            {
                var f = _localFrame;
                FrameBundle bundle;
                if (!_deltaBundles.TryGetValue(f, out bundle))
                {
                    if (_options.Policy == FrameSyncPolicy.Lockstep && _pendingBundles.TryGetValue(f, out var live))
                    {
                        bundle = live;
                    }
                    else
                    {
                        FailResume(FrameSyncAbortReason.ResyncExhausted);
                        return;
                    }
                }

                _deltaBundles.Remove(f);
                _pendingBundles.Remove(f);

                if (_options.Policy == FrameSyncPolicy.Lockstep)
                {
                    hasLastLockstepBundle = true;
                    lastLockstepBundle = bundle;
                    OnFrameBundle?.Invoke(bundle);
                }
                else
                {
                    // Relay：按 Seq 顺序投递该帧输入
                    DeliverRelayBundle(bundle);
                }

                OnLocalFrameAdvanced?.Invoke(f);
                _localFrame = f + 1;
            }

            _isCatchingUp = false;
            if (hasLastLockstepBundle && IsPredictionActive) UpdateLastAuthorityInputs(lastLockstepBundle);
            CompleteResume();
        }

        private void CompleteResume()
        {
            _resumeActive = false;
            _awaitingResumeResponse = false;
            _pendingResumeSend = false;
            _isCatchingUp = false;
            _frozen = false;
            _hasLocalState = true;
            _resumeElapsedMs = 0;
            _deltaBundles.Clear();
            _accumMs = 0;
            _adjustedTickMs = _options.TickMs;
            _authorityLocalFrame = Math.Max(_authorityLocalFrame, _localFrame);
            _predictedHistory.Clear();
            _rollbackSnapshots.Clear();
            _isRollingBack = false;
            if (IsPredictionActive && CaptureState != null)
            {
                var snap = CaptureState(_localFrame);
                if (snap != null) _rollbackSnapshots[_localFrame] = CopyBytes(snap);
            }

            SendHeartbeatNow();
            FlushPendingInputs();
        }

        private void FailResume(FrameSyncAbortReason reason)
        {
            _resumeActive = false;
            _awaitingResumeResponse = false;
            _pendingResumeSend = false;
            _isCatchingUp = false;
            _expectFullRestart = false;
            _resumeElapsedMs = 0;
            _frozen = true;
            NetLog.Warning($"[FrameSync] resume exhausted reason={reason}");
            OnResyncExhausted?.Invoke((int)reason);
        }

        private static byte[] CopyBytes(byte[]? source)
        {
            if (source == null || source.Length == 0) return FrameSyncRpc.EmptyBytes;
            var copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }
    }
}
