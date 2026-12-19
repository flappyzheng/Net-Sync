#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>
    /// 标在程序集上：启用 NetSync.Determinism.Analyzer 的确定性编译期检查（NSD001~NSD007）。
    /// 例如：[assembly: NetSync.Determinism.Deterministic]
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class DeterministicAttribute : Attribute
    {
    }

    /// <summary>
    /// 标在数据 / DTO 类型上：该类型不得包含浮点 / 非确定性类型字段（NSD007）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum)]
    public sealed class DeterministicDataAttribute : Attribute
    {
    }
}
