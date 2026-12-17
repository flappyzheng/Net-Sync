# Third-Party Notices

NetSync includes code adapted from the following open-source projects.

## Fantasy-Next (KCP C# port & WebGL WebSocket bridge)

Files:

- `Runtime/Core/Kcp/kcp_core.cs`, `kcp_types.cs`, `kcp_system.cs`, `Kcp.cs`（KCP C# 移植，源自 Fantasy `Network/Protocol/KCP/Base`）
- `Runtime/Core/KcpNetTransport.cs` 的握手/包头/参数设计参考 Fantasy `KCPClientNetwork.cs` / `KCPSettings.cs`
- `Runtime/Core/WebSocketNetTransport.cs`（WebGL 分支）与 `Runtime/Plugins/WebGL/NetSyncWebSocket.jslib`（浏览器 WebSocket 桥接，参考 Fantasy `WebSocketWebGL.cs` / `FantasyWebSocket.jslib`）

Source: https://github.com/qq362946/Fantasy

```
MIT License

Copyright (c) 2023 qq362946

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

However, the following entity is explicitly prohibited from using, copying,
modifying, or distributing the Software or any of its portions:

泰课在线（https://www.taikr.com/）

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## KCP (original C implementation by skywind3000)

The C# KCP implementation above is a port of the original KCP protocol library:

- https://github.com/skywind3000/kcp — MIT License, Copyright (c) 2016 liris (skywind3000)
