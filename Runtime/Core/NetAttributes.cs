#nullable enable
using System;

namespace NetSync
{
    /// <summary>
    /// 字段级自动同步：服务器权威值在同步 tick（默认 50ms）检查变更并下发；
    /// 客户端收到后写回同名字段，必要时调用 hook（oldValue, newValue）。
    /// 字段类型需可被 <see cref="NetSerializer"/> 序列化（基元/string/数组/List/NetList/[Serializable] 类型）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SyncVarAttribute : Attribute
    {
        /// <summary>同类型上方法名，签名 (T oldValue, T newValue) 或 (object oldValue, object newValue)。</summary>
        public string? Hook;

        /// <summary>Mirror 风格写法：[SyncVar(hook = nameof(OnChanged))]。</summary>
        public string? hook
        {
            get => Hook;
            set => Hook = value;
        }

        public SyncVarAttribute() { }

        public SyncVarAttribute(string hook)
        {
            Hook = hook;
        }
    }

    /// <summary>
    /// 客户端 → 服务器的方法。客户端通过 <c>SendCommand(nameof(CmdX), args...)</c> 发起，
    /// 服务器通过 NetWorld 反射分发并执行；可选末尾参数 <see cref="NetConnection"/> 接收发送方。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class CommandAttribute : Attribute
    {
        /// <summary>为 true 时要求调用方是该对象的 Owner，否则拒绝。</summary>
        public bool RequiresAuthority;

        public bool requiresAuthority
        {
            get => RequiresAuthority;
            set => RequiresAuthority = value;
        }
    }

    /// <summary>服务器 → 所有客户端的方法。服务器通过 <c>SendClientRpc(nameof(RpcX), args...)</c> 发起。</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ClientRpcAttribute : Attribute
    {
    }

    /// <summary>服务器 → 指定客户端的方法。服务器通过 <c>SendTargetRpc(connectionId, nameof(RpcX), args...)</c> 发起。</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class TargetRpcAttribute : Attribute
    {
    }

    /// <summary>
    /// 仅允许在服务器端执行。框架在 RPC 分发时会校验；直接调用时请配合 <c>if (!IsServer) return;</c>
    /// 或通过 NetWorld.InvokeGuarded 调用（无 IL 织入，普通方法调用不会被运行时拦截）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
    public sealed class ServerAttribute : Attribute
    {
    }

    /// <summary>仅允许在客户端执行。框架在 RPC 分发时会校验；语义同 <see cref="ServerAttribute"/>。</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
    public sealed class ClientAttribute : Attribute
    {
    }
}
