// NetSync 浏览器 WebSocket 桥接（WebGL），C# 端见 Runtime/Core/WebSocketNetTransport.cs。
// 思路参考 Fantasy 的 WebGL WebSocket 桥接（MIT），只保留 NetSync 需要的：连接、发送二进制、关闭，以及打开/消息/关闭三个回调。
var NetSyncWebSocketLibrary =
{
    $netSyncWebSocket:
    {
        instances: {},
        lastId: 0,
        onOpen: 0,
        onMessage: 0,
        onClose: 0
    },

    NetSyncWebSocketInit: function (onOpen, onMessage, onClose)
    {
        netSyncWebSocket.onOpen = onOpen;
        netSyncWebSocket.onMessage = onMessage;
        netSyncWebSocket.onClose = onClose;
    },

    // 返回连接编号；地址无效或 https 页面里用 ws:// 时浏览器会直接抛异常，返回 -1。
    NetSyncWebSocketConnect: function (urlPtr)
    {
        var ws;

        try
        {
            ws = new WebSocket(UTF8ToString(urlPtr));
        }
        catch (e)
        {
            console.error("[NetSync WebSocket]", e);
            return -1;
        }

        var id = ++netSyncWebSocket.lastId;
        // 二进制消息直接给 ArrayBuffer，不需要再从 Blob 异步读取。
        ws.binaryType = "arraybuffer";
        netSyncWebSocket.instances[id] = ws;

        ws.onopen = function ()
        {
            {{{ makeDynCall('vi', 'netSyncWebSocket.onOpen') }}}(id);
        };

        ws.onmessage = function (ev)
        {
            // length = -1 告诉 C# 收到的是文本消息。
            if (!(ev.data instanceof ArrayBuffer))
            {
                {{{ makeDynCall('viii', 'netSyncWebSocket.onMessage') }}}(id, 0, -1);
                return;
            }

            var array = new Uint8Array(ev.data);
            var buffer = _malloc(array.length);
            HEAPU8.set(array, buffer);

            try
            {
                {{{ makeDynCall('viii', 'netSyncWebSocket.onMessage') }}}(id, buffer, array.length);
            }
            finally
            {
                _free(buffer);
            }
        };

        // 连接失败时浏览器先触发 onerror 再触发 onclose，所以只处理 onclose。
        ws.onclose = function (ev)
        {
            delete netSyncWebSocket.instances[id];
            {{{ makeDynCall('vii', 'netSyncWebSocket.onClose') }}}(id, ev.code);
        };

        return id;
    },

    NetSyncWebSocketSend: function (id, bufferPtr, length)
    {
        var ws = netSyncWebSocket.instances[id];

        if (!ws || ws.readyState !== 1)
        {
            return -1;
        }

        // slice 会复制一份，之后 C# 可以立刻复用这块内存。
        ws.send(HEAPU8.slice(bufferPtr, bufferPtr + length));
        return 0;
    },

    // C# 主动关闭：之后这个连接的事件都不再回调 C#。
    NetSyncWebSocketClose: function (id)
    {
        var ws = netSyncWebSocket.instances[id];

        if (!ws)
        {
            return;
        }

        delete netSyncWebSocket.instances[id];
        ws.onopen = null;
        ws.onmessage = null;
        ws.onclose = null;
        ws.close(1000);
    }
};

autoAddDeps(NetSyncWebSocketLibrary, "$netSyncWebSocket");
mergeInto(LibraryManager.library, NetSyncWebSocketLibrary);
