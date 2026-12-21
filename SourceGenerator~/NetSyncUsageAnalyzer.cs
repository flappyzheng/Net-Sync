using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace NetSync.SourceGenerator
{
    /// <summary>
    /// NetSync 框架约定检查：
    /// NETSYNC101 Error: [SyncVar] 字段类型不得引用网络实体（NetworkBehaviour / NetworkIdentity / UnityEngine.Object 等）；
    /// NETSYNC102 Error: [Command]/[ClientRpc]/[TargetRpc] 方法参数或返回值不得引用网络实体；
    /// NETSYNC103 Error: Runtime/Core 目录下的纯 C# 源码禁止引用 UnityEngine。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class NetSyncUsageAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "NetSync.Usage";

        public static readonly DiagnosticDescriptor SyncVarEntityRule = new DiagnosticDescriptor(
            "NETSYNC101",
            "SyncVar 字段不得引用网络实体",
            "[SyncVar] 字段 {0} 的类型 {1} 是网络实体/UnityEngine 对象，无法按值同步；请同步 ID 或基础数据",
            Category,
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor RpcEntityRule = new DiagnosticDescriptor(
            "NETSYNC102",
            "RPC 参数/返回值不得引用网络实体",
            "[{0}] 方法 {1} 的{2}类型 {3} 是网络实体/UnityEngine 对象，无法序列化；请传 NetId 或基础数据",
            Category,
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor CoreUnityEngineRule = new DiagnosticDescriptor(
            "NETSYNC103",
            "Runtime/Core 禁止引用 UnityEngine",
            "Runtime/Core 下的纯 C# 源码禁止引用 UnityEngine：{0}",
            Category,
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);

        private static readonly HashSet<string> BannedEntityFullNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "NetSync.NetworkBehaviour",
            "NetSync.NetworkIdentity",
            "NetSync.NetConnection",
            "UnityEngine.Object",
            "UnityEngine.GameObject",
            "UnityEngine.Component",
            "UnityEngine.Behaviour",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.Transform",
            "UnityEngine.ScriptableObject",
        };

        private static readonly HashSet<string> BannedSimpleNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "NetworkBehaviour",
            "NetworkIdentity",
            "GameObject",
            "MonoBehaviour",
            "ScriptableObject",
        };

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(SyncVarEntityRule, RpcEntityRule, CoreUnityEngineRule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();

            context.RegisterSymbolAction(AnalyzeField, SymbolKind.Field);
            context.RegisterSymbolAction(AnalyzeMethod, SymbolKind.Method);
            context.RegisterCompilationStartAction(start =>
            {
                start.RegisterSemanticModelAction(AnalyzeCoreModel);
            });
        }

        // ---------------- NETSYNC101 ----------------

        private static void AnalyzeField(SymbolAnalysisContext context)
        {
            var field = (IFieldSymbol)context.Symbol;
            if (field.IsImplicitlyDeclared || field.IsStatic) return;
            if (!HasAttribute(field, "NetSync.SyncVarAttribute")) return;

            var banned = FindBannedType(field.Type, 0);
            if (banned == null) return;
            context.ReportDiagnostic(Diagnostic.Create(
                SyncVarEntityRule,
                field.Locations.FirstOrDefault() ?? Location.None,
                field.Name,
                banned));
        }

        // ---------------- NETSYNC102 ----------------

        private static void AnalyzeMethod(SymbolAnalysisContext context)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (method.MethodKind != MethodKind.Ordinary) return;

            var attrName = GetRpcAttributeSimpleName(method);
            if (attrName == null) return;

            var returnBanned = FindBannedType(method.ReturnType, 0);
            if (returnBanned != null && method.ReturnType.SpecialType != SpecialType.System_Void)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    RpcEntityRule,
                    method.Locations.FirstOrDefault() ?? Location.None,
                    attrName,
                    method.Name,
                    "返回值",
                    returnBanned));
            }

            foreach (var parameter in method.Parameters)
            {
                var banned = FindBannedType(parameter.Type, 0);
                if (banned == null) continue;
                context.ReportDiagnostic(Diagnostic.Create(
                    RpcEntityRule,
                    parameter.Locations.FirstOrDefault() ?? method.Locations.FirstOrDefault() ?? Location.None,
                    attrName,
                    method.Name,
                    "参数 " + parameter.Name + " ",
                    banned));
            }
        }

        private static string? GetRpcAttributeSimpleName(IMethodSymbol method)
        {
            foreach (var attr in method.GetAttributes())
            {
                var cls = attr.AttributeClass;
                if (cls == null) continue;
                var full = cls.ToDisplayString();
                if (full == "NetSync.CommandAttribute") return "Command";
                if (full == "NetSync.ClientRpcAttribute") return "ClientRpc";
                if (full == "NetSync.TargetRpcAttribute") return "TargetRpc";
            }

            return null;
        }

        private static bool HasAttribute(ISymbol symbol, string fullName)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                var cls = attr.AttributeClass;
                if (cls == null) continue;
                var full = cls.ToDisplayString();
                if (full == fullName) return true;
            }

            return false;
        }

        private static string? FindBannedType(ITypeSymbol type, int depth)
        {
            if (depth > 8) return null;
            if (type == null) return null;

            if (type is IArrayTypeSymbol array)
            {
                return FindBannedType(array.ElementType, depth + 1);
            }

            if (type is IPointerTypeSymbol pointer)
            {
                return FindBannedType(pointer.PointedAtType, depth + 1);
            }

            // 基类链检查（NetworkBehaviour / MonoBehaviour 等子类也算）
            for (var t = type; t != null; t = t.BaseType)
            {
                var full = t.ToDisplayString();
                if (BannedEntityFullNames.Contains(full)) return full;
            }

            // 未解析/跨程序集时按名称兜底（如 UnityEngine 未被引用时）
            if (type.TypeKind == TypeKind.Error || type.ContainingNamespace == null)
            {
                if (BannedSimpleNames.Contains(type.Name)) return type.Name;
            }
            else
            {
                var ns = type.ContainingNamespace.ToDisplayString();
                if ((ns == "NetSync" || ns == "UnityEngine" || ns.StartsWith("UnityEngine.", StringComparison.Ordinal))
                    && BannedSimpleNames.Contains(type.Name))
                {
                    return type.ToDisplayString();
                }
            }

            if (type is INamedTypeSymbol named && named.IsGenericType)
            {
                foreach (var arg in named.TypeArguments)
                {
                    var banned = FindBannedType(arg, depth + 1);
                    if (banned != null) return banned;
                }
            }

            return null;
        }

        // ---------------- NETSYNC103 ----------------

        private static void AnalyzeCoreModel(SemanticModelAnalysisContext context)
        {
            var tree = context.SemanticModel.SyntaxTree;
            var path = (tree.FilePath ?? string.Empty).Replace('\\', '/');
            if (!IsNetSyncCorePath(path)) return;

            var root = tree.GetRoot(context.CancellationToken);
            var model = context.SemanticModel;

            foreach (var node in root.DescendantNodes())
            {
                if (node is UsingDirectiveSyntax usingDirective)
                {
                    var name = usingDirective.Name?.ToString() ?? string.Empty;
                    if (name == "UnityEngine" || name.StartsWith("UnityEngine.", StringComparison.Ordinal))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(CoreUnityEngineRule, usingDirective.GetLocation(), "using " + name));
                    }

                    continue;
                }

                if (node is IdentifierNameSyntax || node is QualifiedNameSyntax || node is GenericNameSyntax)
                {
                    var symbolInfo = model.GetSymbolInfo(node, context.CancellationToken);
                    var symbol = symbolInfo.Symbol ?? symbolInfo.CandidateSymbols.FirstOrDefault();
                    if (symbol == null) continue;
                    var ns = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
                    if (ns == "UnityEngine" || ns.StartsWith("UnityEngine.", StringComparison.Ordinal))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(CoreUnityEngineRule, node.GetLocation(), symbol.ToDisplayString()));
                    }
                }
            }
        }

        /// <summary>
        /// 仅命中 NetSync 包自身的 Runtime/Core（本地仓库 ../NetSync/Runtime/Core、UPM PackageCache com.netsync.framework@*、或包内相对路径），
        /// 避免误伤业务工程里同名的 Assets/.../Runtime/Core 目录（如第三方插件）。
        /// </summary>
        private static bool IsNetSyncCorePath(string normalizedPath)
        {
            if (normalizedPath.StartsWith("Runtime/Core/", StringComparison.OrdinalIgnoreCase)) return true;
            if (normalizedPath.IndexOf("/NetSync/Runtime/Core/", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (normalizedPath.IndexOf("/Net-Sync/Runtime/Core/", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (normalizedPath.IndexOf("com.netsync.framework", StringComparison.OrdinalIgnoreCase) >= 0
                && normalizedPath.IndexOf("/Runtime/Core/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return false;
        }
    }
}
