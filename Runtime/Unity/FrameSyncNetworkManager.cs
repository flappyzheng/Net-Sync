#nullable enable
using System;
using UnityEngine;
using NetSync.FrameSync;

namespace NetSync
{
    /// <summary>
    /// 可选便捷组件（挂在 NetworkManager 同对象上）：转发帧同步通道的控制调用与默认选项。
    /// 业务也可以直接持有 FrameSyncChannel&lt;TInput&gt;，不强制使用本组件。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class FrameSyncNetworkManager : MonoBehaviour
    {
        [Header("默认选项（业务创建通道时可读取）")]
        [SerializeField] private FrameSyncPolicy _policy = FrameSyncPolicy.Relay;

        [SerializeField] private int _tickMs = 50;

        [SerializeField] private int _inputDelayFrames = 2;

        [SerializeField] private int _maxPlayers = 2;

        private IFrameSyncChannel? _channel;

        public IFrameSyncChannel? Channel => _channel;

        public FrameSyncOptions CreateDefaultOptions()
        {
            var options = FrameSyncOptions.Default;
            options.Policy = _policy;
            options.TickMs = _tickMs;
            options.InputDelayFrames = _inputDelayFrames;
            options.MaxPlayers = _maxPlayers;
            return options;
        }

        public void Attach(IFrameSyncChannel channel)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        }

        public void Attach(IFrameSyncChannelSink sink)
        {
            Attach((IFrameSyncChannel)sink);
        }

        public void Detach()
        {
            _channel = null;
        }

        public void StartMatch(int startFrame, byte[] startPayload)
        {
            _channel?.StartMatch(startFrame, startPayload);
        }

        public void Pause()
        {
            _channel?.Pause();
        }

        public void Resume()
        {
            _channel?.Resume();
        }

        public void EndMatch(int finalFrame)
        {
            _channel?.EndMatch(finalFrame);
        }

        public void RequestCheckpoint(int connectionId, int frame)
        {
            _channel?.RequestCheckpoint(connectionId, frame);
        }

        public void RequestResync(int slot, int frame)
        {
            _channel?.RequestResync(slot, frame);
        }

        public void OnTransportConnected()
        {
            _channel?.OnTransportConnected();
        }

        public void OnTransportDisconnected()
        {
            _channel?.OnTransportDisconnected();
        }
    }
}
