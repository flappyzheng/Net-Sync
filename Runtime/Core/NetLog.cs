#nullable enable
using System;

namespace NetSync
{
    /// <summary>框架日志出口；Unity 侧可替换为 Debug.LogWarning / Debug.LogError。</summary>
    public static class NetLog
    {
        public static Action<string> Warning = message => Console.WriteLine("[NetSync][WARN] " + message);

        public static Action<string> Error = message => Console.WriteLine("[NetSync][ERROR] " + message);

        public static Action<string> Info = message => { };
    }
}
