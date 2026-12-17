#nullable enable
using System;

namespace NetSync
{
    /// <summary>
    /// 源生成器为 partial 业务类实现的快速路径（显式接口实现，不污染业务类命名空间）。
    /// 运行时检测到该接口时跳过反射 FieldInfo/MethodInfo，直接访问字段与调用方法；
    /// 未生成（非 partial 或生成器未启用）时自动回退到反射实现。
    /// 成员顺序/方法 ID 与 NetMeta 反射元数据完全一致。
    /// </summary>
    public interface INetSyncGenerated
    {
        void NetWriteSyncVars(NetWriter writer);

        /// <summary>客户端应用服务器快照：写回全部 SyncVar 字段，值变化时调用 hook(old, new)。</summary>
        void NetApplySyncVars(NetReader reader);

        /// <summary>Host/Local 本地 hook：previousState 为上一次已同步的 SyncVar 字节，只比较并触发 hook，不改字段。</summary>
        void NetInvokeLocalSyncHooks(NetReader previousState);

        /// <summary>按方法 id 把 object[] 参数序列化到 writer（替代反射参数类型循环）。</summary>
        void NetWriteRpcArgs(NetWriter writer, int methodId, object?[] args);

        /// <summary>按方法 id 从 reader 读取参数（替代反射）。</summary>
        object?[] NetReadRpcArgs(NetReader reader, int methodId);

        /// <summary>按方法 id 直接调用目标 RPC 方法（替代 MethodInfo.Invoke）。</summary>
        void NetInvokeRpc(int methodId, object?[] args, NetConnection? sender);

        /// <summary>
        /// 零分配接收路径：直接从 reader 读取参数并调用目标方法，不经过 object[] 装箱数组。
        /// </summary>
        void NetReadAndInvokeRpc(NetReader reader, int methodId, NetConnection? sender);
    }
}
