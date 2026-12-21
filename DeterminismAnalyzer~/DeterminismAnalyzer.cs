#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace NetSync.Determinism.Analyzer
{
    /// <summary>
    /// 编译期确定性检查（仅对带 [assembly: NetSync.Determinism.Deterministic] 的程序集生效）：
    /// NSD001 Error: float/double/decimal 类型；
    /// NSD002 Error: System.Math/MathF/Random、DateTime.Now/UtcNow/Today、DateTimeOffset.Now/UtcNow、Stopwatch、Environment.TickCount*、Guid.NewGuid()、System.Threading.* / Tasks.*；
    /// NSD003 Error: 未显式 InvariantCulture 的数值 Parse/TryParse/ToString/string.Format；
    /// NSD004 Warning: foreach/Keys/Values 遍历 Dictionary<,>/HashSet&lt;&gt;（上一行 // deterministic-allow: 原因 可豁免）；
    /// NSD005 Error: string.GetHashCode()；
    /// NSD006 Error: unsafe / DllImport / Marshal.* 平台相关代码；
    /// NSD007 Error: [DeterministicData] 类型含上述禁止类型。
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DeterminismAnalyzer : DiagnosticAnalyzer
    {
        private const string Category = "NetSync.Determinism";

        public static readonly DiagnosticDescriptor Nsd001 = new DiagnosticDescriptor(
            "NSD001", "禁止浮点类型", "确定性程序集禁止使用 {0} 类型", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd002 = new DiagnosticDescriptor(
            "NSD002", "禁止非确定性 API", "确定性程序集禁止调用 {0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd003 = new DiagnosticDescriptor(
            "NSD003", "必须显式 InvariantCulture", "{0} 需要显式传入 CultureInfo.InvariantCulture", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd004 = new DiagnosticDescriptor(
            "NSD004", "无序集合遍历", "遍历 {0} 顺序不确定，建议改用有序结构（上一行 // deterministic-allow: 原因 可豁免）", Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd005 = new DiagnosticDescriptor(
            "NSD005", "禁止 string.GetHashCode", "确定性程序集禁止使用 string.GetHashCode()（哈希随机化跨进程不一致）", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd006 = new DiagnosticDescriptor(
            "NSD006", "禁止平台相关代码", "确定性程序集禁止使用平台相关代码：{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public static readonly DiagnosticDescriptor Nsd007 = new DiagnosticDescriptor(
            "NSD007", "确定性数据含禁止类型", "确定性数据成员 {0} 使用了禁止类型 {1}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            ImmutableArray.Create(Nsd001, Nsd002, Nsd003, Nsd004, Nsd005, Nsd006, Nsd007);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();

            context.RegisterCompilationStartAction(start =>
            {
                if (!IsDeterministicAssembly(start.Compilation)) return;

                start.RegisterSyntaxNodeAction(AnalyzePredefinedType, SyntaxKind.PredefinedType);
                start.RegisterSyntaxNodeAction(AnalyzeIdentifierName, SyntaxKind.IdentifierName);
                start.RegisterSyntaxNodeAction(AnalyzeNumericLiteral, SyntaxKind.NumericLiteralExpression);
                start.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
                start.RegisterOperationAction(AnalyzeObjectCreation, OperationKind.ObjectCreation);
                start.RegisterOperationAction(AnalyzePropertyReference, OperationKind.PropertyReference);
                start.RegisterOperationAction(AnalyzeFieldReference, OperationKind.FieldReference);
                start.RegisterOperationAction(AnalyzeForEach, OperationKind.Loop);
                start.RegisterSyntaxNodeAction(AnalyzeUnsafeSyntax, SyntaxKind.UnsafeStatement, SyntaxKind.PointerType, SyntaxKind.StackAllocArrayCreationExpression, SyntaxKind.FunctionPointerType);
                start.RegisterSyntaxNodeAction(AnalyzeAttribute, SyntaxKind.Attribute);
                start.RegisterSyntaxNodeAction(AnalyzeMemberDeclaration, SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.ClassDeclaration, SyntaxKind.StructDeclaration);
                start.RegisterSymbolAction(AnalyzeNamedType, SymbolKind.NamedType);
            });
        }

        private static bool IsDeterministicAssembly(Compilation compilation)
        {
            foreach (var attr in compilation.Assembly.GetAttributes())
            {
                if (IsAttribute(attr, "NetSync.Determinism.Deterministic")) return true;
            }

            return false;
        }

        private static bool IsAttribute(AttributeData attr, string fullName)
        {
            var cls = attr.AttributeClass;
            if (cls == null) return false;
            var name = cls.ToDisplayString();
            return name == fullName || name == fullName + "Attribute";
        }

        // ---------------- NSD001 ----------------

        private static void AnalyzePredefinedType(SyntaxNodeAnalysisContext context)
        {
            var node = (PredefinedTypeSyntax)context.Node;
            var kind = node.Keyword.Kind();
            if (kind == SyntaxKind.FloatKeyword || kind == SyntaxKind.DoubleKeyword || kind == SyntaxKind.DecimalKeyword)
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd001, node.GetLocation(), node.Keyword.Text));
            }
        }

        private static void AnalyzeIdentifierName(SyntaxNodeAnalysisContext context)
        {
            var node = (IdentifierNameSyntax)context.Node;
            if (node.Identifier.Text == "var") return; // var 推断类型由字面量/表达式自身检查，避免误报
            var symbol = context.SemanticModel.GetSymbolInfo(node, context.CancellationToken).Symbol;
            if (symbol is INamedTypeSymbol named && IsFloatType(named))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd001, node.GetLocation(), named.ToDisplayString()));
            }
        }

        private static void AnalyzeNumericLiteral(SyntaxNodeAnalysisContext context)
        {
            var node = (LiteralExpressionSyntax)context.Node;
            var type = context.SemanticModel.GetTypeInfo(node, context.CancellationToken).Type;
            if (type != null && IsFloatType(type))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd001, node.GetLocation(), type.ToDisplayString()));
            }
        }

        private static bool IsFloatType(ITypeSymbol type)
        {
            return type.SpecialType == SpecialType.System_Single
                   || type.SpecialType == SpecialType.System_Double
                   || type.SpecialType == SpecialType.System_Decimal;
        }

        // ---------------- NSD002 / NSD003 / NSD005 / NSD006 ----------------

        private static void AnalyzeInvocation(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var method = invocation.TargetMethod;
            var container = method.ContainingType;
            if (container == null) return;

            var fullType = container.ToDisplayString();
            var ns = container.ContainingNamespace?.ToDisplayString() ?? string.Empty;

            // NSD002
            if (fullType == "System.Math" || fullType == "System.MathF"
                || fullType == "System.Random"
                || fullType == "System.Diagnostics.Stopwatch"
                || IsSystemThreading(ns)
                || (fullType == "System.Guid" && method.Name == "NewGuid"))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd002, invocation.Syntax.GetLocation(), fullType + "." + method.Name));
                return;
            }

            // NSD006
            if (fullType == "System.Runtime.InteropServices.Marshal")
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd006, invocation.Syntax.GetLocation(), fullType + "." + method.Name));
                return;
            }

            // NSD005
            if (method.Name == "GetHashCode")
            {
                var receiver = invocation.Instance?.Type;
                if (method.ContainingType.SpecialType == SpecialType.System_String
                    || (receiver != null && receiver.SpecialType == SpecialType.System_String))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Nsd005, invocation.Syntax.GetLocation()));
                    return;
                }
            }

            // NSD003
            var isNumericParse = (method.Name == "Parse" || method.Name == "TryParse") && IsNumericType(container);
            var isNumericToString = method.Name == "ToString" && (IsNumericType(container) || (invocation.Instance != null && IsNumericType(invocation.Instance.Type)));
            var isStringFormat = method.Name == "Format" && container.SpecialType == SpecialType.System_String;
            if ((isNumericParse || isNumericToString || isStringFormat) && !HasInvariantCulture(invocation))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd003, invocation.Syntax.GetLocation(), fullType + "." + method.Name));
            }
        }

        private static bool IsNumericType(ITypeSymbol? type)
        {
            if (type == null) return false;
            switch (type.SpecialType)
            {
                case SpecialType.System_Byte:
                case SpecialType.System_SByte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return true;
                default:
                    return false;
            }
        }

        private static bool HasInvariantCulture(IInvocationOperation invocation)
        {
            foreach (var arg in invocation.Arguments)
            {
                if (IsInvariantCultureValue(arg.Value)) return true;
            }

            return false;
        }

        private static bool IsInvariantCultureValue(IOperation value)
        {
            if (value is IPropertyReferenceOperation prop && prop.Property.Name == "InvariantCulture"
                && prop.Property.ContainingType?.ToDisplayString() == "System.Globalization.CultureInfo")
            {
                return true;
            }

            if (value is IConversionOperation conv) return IsInvariantCultureValue(conv.Operand);
            return value.Syntax.ToString().IndexOf("InvariantCulture", StringComparison.Ordinal) >= 0;
        }

        private static void AnalyzeObjectCreation(OperationAnalysisContext context)
        {
            var creation = (IObjectCreationOperation)context.Operation;
            var type = creation.Type;
            if (type == null) return;
            var fullType = type.ToDisplayString();
            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;

            if (IsFloatType(type))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd001, creation.Syntax.GetLocation(), fullType));
                return;
            }

            if (fullType == "System.Random" || fullType == "System.Diagnostics.Stopwatch" || IsSystemThreading(ns))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd002, creation.Syntax.GetLocation(), "new " + fullType));
            }
        }

        private static void AnalyzePropertyReference(OperationAnalysisContext context)
        {
            var reference = (IPropertyReferenceOperation)context.Operation;
            var prop = reference.Property;
            var container = prop.ContainingType;
            if (container == null) return;
            var fullType = container.ToDisplayString();
            var ns = container.ContainingNamespace?.ToDisplayString() ?? string.Empty;

            // NSD002
            if ((fullType == "System.DateTime" && (prop.Name == "Now" || prop.Name == "UtcNow" || prop.Name == "Today"))
                || (fullType == "System.DateTimeOffset" && (prop.Name == "Now" || prop.Name == "UtcNow"))
                || (fullType == "System.Environment" && prop.Name.StartsWith("TickCount", StringComparison.Ordinal))
                || (fullType == "System.Random" && prop.Name == "Shared")
                || ((fullType == "System.Math" || fullType == "System.MathF") && prop.Name == "PI")
                || fullType == "System.Diagnostics.Stopwatch"
                || IsSystemThreading(ns))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd002, reference.Syntax.GetLocation(), fullType + "." + prop.Name));
                return;
            }

            // NSD004
            if ((prop.Name == "Keys" || prop.Name == "Values") && IsUnorderedCollection(container))
            {
                if (!IsAllowedByComment(reference.Syntax))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Nsd004, reference.Syntax.GetLocation(), fullType));
                }
            }
        }

        private static void AnalyzeFieldReference(OperationAnalysisContext context)
        {
            var reference = (IFieldReferenceOperation)context.Operation;
            var field = reference.Field;
            var container = field.ContainingType;
            if (container == null) return;
            var fullType = container.ToDisplayString();
            // NSD002：Math.PI / MathF.PI 是常量字段而非属性
            if ((fullType == "System.Math" || fullType == "System.MathF") && field.Name == "PI")
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd002, reference.Syntax.GetLocation(), fullType + "." + field.Name));
            }
        }

        private static void AnalyzeForEach(OperationAnalysisContext context)
        {
            var loop = context.Operation as IForEachLoopOperation;
            if (loop == null) return;
            var collectionType = loop.Collection.Type;
            if (collectionType != null && IsUnorderedCollection(collectionType))
            {
                if (!IsAllowedByComment(loop.Syntax))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Nsd004, loop.Syntax.GetLocation(), collectionType.ToDisplayString()));
                }
            }
        }

        private static bool IsUnorderedCollection(ITypeSymbol type)
        {
            var named = type as INamedTypeSymbol;
            if (named == null) return false;
            var original = named.OriginalDefinition.ToDisplayString();
            return original == "System.Collections.Generic.Dictionary<TKey, TValue>"
                   || original == "System.Collections.Generic.HashSet<T>"
                   || original == "System.Collections.Generic.IDictionary<TKey, TValue>"
                   || original == "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"
                   || original == "System.Collections.Generic.ISet<T>";
        }

        private static bool IsAllowedByComment(SyntaxNode node)
        {
            var pos = node.GetLocation().GetLineSpan().StartLinePosition.Line;
            if (pos <= 0) return false;
            var text = node.SyntaxTree.GetText();
            var prevLine = text.Lines[pos - 1].ToString();
            return prevLine.IndexOf("deterministic-allow:", StringComparison.Ordinal) >= 0;
        }

        private static bool IsSystemThreading(string ns)
        {
            return ns == "System.Threading" || ns.StartsWith("System.Threading.", StringComparison.Ordinal);
        }

        // ---------------- NSD006 ----------------

        private static void AnalyzeUnsafeSyntax(SyntaxNodeAnalysisContext context)
        {
            var node = context.Node;
            context.ReportDiagnostic(Diagnostic.Create(Nsd006, node.GetLocation(), node.Kind().ToString()));
        }

        private static void AnalyzeMemberDeclaration(SyntaxNodeAnalysisContext context)
        {
            var member = (MemberDeclarationSyntax)context.Node;
            foreach (var modifier in member.Modifiers)
            {
                if (modifier.IsKind(SyntaxKind.UnsafeKeyword))
                {
                    context.ReportDiagnostic(Diagnostic.Create(Nsd006, modifier.GetLocation(), "unsafe modifier"));
                    return;
                }
            }
        }

        private static void AnalyzeAttribute(SyntaxNodeAnalysisContext context)
        {
            var attr = (AttributeSyntax)context.Node;
            var name = attr.Name.ToString();
            if (name == "DllImport" || name == "DllImportAttribute" || name == "LibraryImport" || name == "LibraryImportAttribute"
                || name.EndsWith(".DllImport", StringComparison.Ordinal) || name.EndsWith(".DllImportAttribute", StringComparison.Ordinal)
                || name.EndsWith(".LibraryImport", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(Nsd006, attr.GetLocation(), name));
            }
        }

        // ---------------- NSD007 ----------------

        private static void AnalyzeNamedType(SymbolAnalysisContext context)
        {
            var type = (INamedTypeSymbol)context.Symbol;
            var hasAttr = type.GetAttributes().Any(a => IsAttribute(a, "NetSync.Determinism.DeterministicData"));
            if (!hasAttr) return;

            foreach (var member in type.GetMembers())
            {
                ITypeSymbol? memberType = null;
                Location? location = null;
                if (member is IFieldSymbol field && !field.IsImplicitlyDeclared)
                {
                    memberType = field.Type;
                    location = field.Locations.FirstOrDefault();
                }
                else if (member is IPropertySymbol property && !property.IsImplicitlyDeclared)
                {
                    memberType = property.Type;
                    location = property.Locations.FirstOrDefault();
                }

                if (memberType == null || location == null) continue;
                var banned = FindBannedType(memberType);
                if (banned != null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(Nsd007, location, type.Name + "." + member.Name, banned));
                }
            }
        }

        private static string? FindBannedType(ITypeSymbol type, int depth = 0)
        {
            if (depth > 8) return null;
            if (IsFloatType(type)) return type.ToDisplayString();
            if (type.TypeKind == TypeKind.Pointer || type.TypeKind == TypeKind.FunctionPointer) return type.ToDisplayString();

            var full = type.ToDisplayString();
            if (full == "System.Random" || full == "System.Diagnostics.Stopwatch"
                || full == "System.DateTime" || full == "System.DateTimeOffset")
            {
                return full;
            }

            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            if (IsSystemThreading(ns)) return full;

            if (type is IArrayTypeSymbol array)
            {
                return FindBannedType(array.ElementType, depth + 1);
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
    }
}
