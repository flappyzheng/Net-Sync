#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace NetSync
{
    internal enum RpcKind : byte
    {
        Command = 0,
        ClientRpc = 1,
        TargetRpc = 2,
    }

    internal sealed class SyncFieldMeta
    {
        public FieldInfo Field = null!;
        public string? HookName;
        public MethodInfo? Hook;
        public bool IsNetList;
        public bool IsList;
        public bool IsArray;
    }

    internal sealed class RpcParamMeta
    {
        public string Name = string.Empty;
        public Type Type = typeof(object);
    }

    internal sealed class RpcMethodMeta
    {
        public MethodInfo Method = null!;
        public int Id;
        public RpcKind Kind;
        public bool RequiresAuthority;
        public bool ServerGuard;
        public bool ClientGuard;
        public RpcParamMeta[] Params = Array.Empty<RpcParamMeta>();
        public bool HasConnectionParam;
    }

    /// <summary>按类型缓存的同步字段 / RPC 方法反射元数据。</summary>
    internal sealed class NetMeta
    {
        private static readonly ConcurrentDictionary<Type, NetMeta> Cache = new ConcurrentDictionary<Type, NetMeta>();

        public Type Type = null!;
        public SyncFieldMeta[] SyncFields = Array.Empty<SyncFieldMeta>();
        public RpcMethodMeta[] RpcMethods = Array.Empty<RpcMethodMeta>();

        public static NetMeta For(Type type)
        {
            return Cache.GetOrAdd(type, Build);
        }

        public RpcMethodMeta? FindMethod(string methodName, RpcKind kind)
        {
            RpcMethodMeta? found = null;
            for (var i = 0; i < RpcMethods.Length; i++)
            {
                var m = RpcMethods[i];
                if (m.Kind != kind || !string.Equals(m.Method.Name, methodName, StringComparison.Ordinal)) continue;
                if (found != null)
                {
                    NetLog.Warning($"RPC 方法重载不支持按名调用，忽略后续重载: {Type.Name}.{methodName}");
                    break;
                }

                found = m;
            }

            return found;
        }

        private static NetMeta Build(Type type)
        {
            var meta = new NetMeta { Type = type };

            // ---- SyncVar 字段 ----
            var fields = new List<SyncFieldMeta>();
            var hierarchy = new List<Type>();
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                hierarchy.Add(t);
            }

            for (var h = hierarchy.Count - 1; h >= 0; h--)
            {
                var declared = hierarchy[h].GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (var i = 0; i < declared.Length; i++)
                {
                    var field = declared[i];
                    var attr = field.GetCustomAttribute<SyncVarAttribute>();
                    if (attr == null) continue;
                    if (field.IsStatic || field.IsLiteral || field.IsInitOnly && !IsReadOnlyNetList(field.FieldType))
                    {
                        NetLog.Warning($"[SyncVar] 不支持 static/const/readonly 字段: {type.Name}.{field.Name}");
                        continue;
                    }

                    if (!NetSerializer.IsSupported(field.FieldType))
                    {
                        NetLog.Warning($"[SyncVar] 字段类型不可序列化: {type.Name}.{field.Name} ({field.FieldType.Name})");
                        continue;
                    }

                    var isNetList = field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(NetList<>);
                    var metaField = new SyncFieldMeta
                    {
                        Field = field,
                        HookName = attr.Hook,
                        IsNetList = isNetList,
                        IsList = field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>),
                        IsArray = field.FieldType.IsArray,
                    };

                    if (!string.IsNullOrEmpty(attr.Hook))
                    {
                        metaField.Hook = ResolveHook(type, attr.Hook!, field.FieldType);
                        if (metaField.Hook == null)
                        {
                            NetLog.Warning($"[SyncVar] 找不到 hook 方法: {type.Name}.{field.Name} -> {attr.Hook}");
                        }
                    }

                    fields.Add(metaField);
                }
            }

            // 字段顺序必须两端一致：统一按字段名序数排序（生成器生成的代码也按同样规则），
            // 不依赖不同运行时反射顺序或源码声明顺序。
            fields.Sort((a, b) => string.CompareOrdinal(a.Field.Name, b.Field.Name));
            meta.SyncFields = fields.ToArray();

            // ---- RPC 方法 ----
            var rpcs = new List<RpcMethodMeta>();
            for (var h = hierarchy.Count - 1; h >= 0; h--)
            {
                var methods = hierarchy[h].GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (var i = 0; i < methods.Length; i++)
                {
                    var method = methods[i];
                    var command = method.GetCustomAttribute<CommandAttribute>();
                    var clientRpc = method.GetCustomAttribute<ClientRpcAttribute>();
                    var targetRpc = method.GetCustomAttribute<TargetRpcAttribute>();
                    var count = (command != null ? 1 : 0) + (clientRpc != null ? 1 : 0) + (targetRpc != null ? 1 : 0);
                    if (count == 0) continue;
                    if (count > 1)
                    {
                        NetLog.Warning($"[RPC] 方法同时标记多种 RPC 特性，已跳过: {type.Name}.{method.Name}");
                        continue;
                    }

                    if (method.IsGenericMethodDefinition || method.ReturnType != typeof(void))
                    {
                        NetLog.Warning($"[RPC] 仅支持非泛型 void 方法: {type.Name}.{method.Name}");
                        continue;
                    }

                    var parameters = method.GetParameters();
                    var hasConnection = parameters.Length > 0 && parameters[parameters.Length - 1].ParameterType == typeof(NetConnection);
                    var wireCount = hasConnection ? parameters.Length - 1 : parameters.Length;
                    var valid = true;
                    var paramList = new RpcParamMeta[wireCount];
                    for (var p = 0; p < wireCount; p++)
                    {
                        var pt = parameters[p].ParameterType;
                        if (!NetSerializer.IsSupported(pt))
                        {
                            NetLog.Warning($"[RPC] 参数类型不可序列化: {type.Name}.{method.Name} 参数 {parameters[p].Name} ({pt.Name})");
                            valid = false;
                        }

                        paramList[p] = new RpcParamMeta { Name = parameters[p].Name ?? string.Empty, Type = pt };
                    }

                    if (!valid) continue;

                    rpcs.Add(new RpcMethodMeta
                    {
                        Method = method,
                        Kind = command != null ? RpcKind.Command : clientRpc != null ? RpcKind.ClientRpc : RpcKind.TargetRpc,
                        RequiresAuthority = command != null && command.RequiresAuthority,
                        ServerGuard = method.GetCustomAttribute<ServerAttribute>() != null || type.GetCustomAttribute<ServerAttribute>() != null,
                        ClientGuard = method.GetCustomAttribute<ClientAttribute>() != null || type.GetCustomAttribute<ClientAttribute>() != null,
                        Params = paramList,
                        HasConnectionParam = hasConnection,
                    });
                }
            }

            // 方法 ID 两端稳定：按 名称 + 参数签名 排序
            rpcs.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.Method.Name, b.Method.Name);
                if (c != 0) return c;
                c = a.Params.Length.CompareTo(b.Params.Length);
                if (c != 0) return c;
                for (var i = 0; i < Math.Min(a.Params.Length, b.Params.Length); i++)
                {
                    c = string.CompareOrdinal(a.Params[i].Type.FullName, b.Params[i].Type.FullName);
                    if (c != 0) return c;
                }

                return a.Kind.CompareTo(b.Kind);
            });

            for (var i = 0; i < rpcs.Count; i++) rpcs[i].Id = i;
            meta.RpcMethods = rpcs.ToArray();
            return meta;
        }

        private static bool IsReadOnlyNetList(Type type)
        {
            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(NetList<>);
        }

        private static MethodInfo? ResolveHook(Type type, string hookName, Type fieldType)
        {
            MethodInfo? fallback = null;
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var methods = t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (var i = 0; i < methods.Length; i++)
                {
                    var method = methods[i];
                    if (!string.Equals(method.Name, hookName, StringComparison.Ordinal)) continue;
                    var ps = method.GetParameters();
                    if (ps.Length != 2) continue;
                    if (ps[0].ParameterType == fieldType && ps[1].ParameterType == fieldType) return method;
                    if (ps[0].ParameterType == typeof(object) && ps[1].ParameterType == typeof(object)) fallback ??= method;
                }
            }

            return fallback;
        }
    }
}
