using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace NetSync.SourceGenerator
{
    [Generator]
    public sealed class NetSyncGenerator : ISourceGenerator
    {
        private const string SyncVarAttr = "NetSync.SyncVarAttribute";
        private const string CommandAttr = "NetSync.CommandAttribute";
        private const string ClientRpcAttr = "NetSync.ClientRpcAttribute";
        private const string TargetRpcAttr = "NetSync.TargetRpcAttribute";
        private const string NetConnectionType = "NetSync.NetConnection";

        public void Initialize(GeneratorInitializationContext context)
        {
            context.RegisterForSyntaxNotifications(() => new Receiver());
        }

        public void Execute(GeneratorExecutionContext context)
        {
            if (!(context.SyntaxReceiver is Receiver receiver)) return;
            var compilation = context.Compilation;
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var decl in receiver.Candidates)
            {
                if (decl.SyntaxTree != null && !compilation.ContainsSyntaxTree(decl.SyntaxTree)) continue;
                var model = compilation.GetSemanticModel(decl.SyntaxTree);
                var symbol = model.GetDeclaredSymbol(decl) as INamedTypeSymbol;
                if (symbol == null || !seen.Add(symbol)) continue;
                try
                {
                    Generate(context, symbol, compilation);
                }
                catch (Exception e)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor("NETSYNC002", "NetSync generator failed", e.Message, "NetSync", DiagnosticSeverity.Warning, true),
                        symbol.Locations.FirstOrDefault() ?? Location.None));
                }
            }
        }

        private sealed class Receiver : ISyntaxReceiver
        {
            public readonly List<ClassDeclarationSyntax> Candidates = new List<ClassDeclarationSyntax>();

            public void OnVisitSyntaxNode(SyntaxNode syntaxNode)
            {
                if (!(syntaxNode is ClassDeclarationSyntax cls)) return;
                if (HasNetSyncAttribute(cls.AttributeLists)) { Candidates.Add(cls); return; }
                foreach (var member in cls.Members)
                {
                    if (HasNetSyncAttribute(member.AttributeLists))
                    {
                        Candidates.Add(cls);
                        return;
                    }
                }
            }

            private static bool HasNetSyncAttribute(SyntaxList<AttributeListSyntax> lists)
            {
                foreach (var list in lists)
                {
                    foreach (var attr in list.Attributes)
                    {
                        var name = attr.Name.ToString();
                        var dot = name.LastIndexOf('.');
                        if (dot >= 0) name = name.Substring(dot + 1);
                        if (name == "SyncVar" || name == "SyncVarAttribute"
                            || name == "Command" || name == "CommandAttribute"
                            || name == "ClientRpc" || name == "ClientRpcAttribute"
                            || name == "TargetRpc" || name == "TargetRpcAttribute")
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }

        private sealed class SyncField
        {
            public IFieldSymbol Field;
            public string HookName;
            public IMethodSymbol Hook;
            public bool IsNetList;
            public ITypeSymbol ListElement;
        }

        private sealed class RpcParam
        {
            public ITypeSymbol Type;
            public string Display;
        }

        private sealed class RpcMethod
        {
            public IMethodSymbol Method;
            public int Id;
            public int Kind; // 0 Command, 1 ClientRpc, 2 TargetRpc
            public bool HasConnectionParam;
            public List<RpcParam> WireParams = new List<RpcParam>();
        }

        private static bool HasAttr(ISymbol symbol, string fullName)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass != null && attr.AttributeClass.ToDisplayString() == fullName) return true;
            }

            return false;
        }

        private static AttributeData GetAttr(ISymbol symbol, string fullName)
        {
            foreach (var attr in symbol.GetAttributes())
            {
                if (attr.AttributeClass != null && attr.AttributeClass.ToDisplayString() == fullName) return attr;
            }

            return null;
        }

        private static string HookFromAttr(AttributeData attr)
        {
            if (attr == null) return null;
            foreach (var pair in attr.NamedArguments)
            {
                if (pair.Key == "Hook" || pair.Key == "hook")
                {
                    return pair.Value.Value as string;
                }
            }

            if (attr.ConstructorArguments.Length > 0)
            {
                return attr.ConstructorArguments[0].Value as string;
            }

            return null;
        }

        private static bool TypeHasNetSyncMembers(INamedTypeSymbol type)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol && HasAttr(member, SyncVarAttr)) return true;
                if (member is IMethodSymbol && (HasAttr(member, CommandAttr) || HasAttr(member, ClientRpcAttr) || HasAttr(member, TargetRpcAttr))) return true;
            }

            return false;
        }

        private static void Generate(GeneratorExecutionContext context, INamedTypeSymbol symbol, Compilation compilation)
        {
            if (symbol.TypeParameters.Length > 0) return;
            if (symbol.TypeKind != TypeKind.Class) return;

            // 只处理本类型声明的成员；基类若也有 NetSync 成员则跳过生成（回退反射），避免字段/方法 ID 错位
            for (var b = symbol.BaseType; b != null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
            {
                if (TypeHasNetSyncMembers(b))
                {
                    Report(context, symbol, "NETSYNC003", $"{symbol.Name} 的基类 {b.Name} 也含 NetSync 成员，跳过生成（回退反射）");
                    return;
                }
            }

            var fields = new List<SyncField>();
            var rpcs = new List<RpcMethod>();

            foreach (var member in symbol.GetMembers())
            {
                if (member is IFieldSymbol field && HasAttr(field, SyncVarAttr))
                {
                    if (field.IsStatic || field.IsConst) continue;
                    var isNetList = IsNetList(field.Type, out var elementType);
                    if (field.IsReadOnly && !isNetList) continue;
                    var attr = GetAttr(field, SyncVarAttr);
                    var hookName = HookFromAttr(attr);
                    IMethodSymbol hook = null;
                    if (!string.IsNullOrEmpty(hookName)) hook = ResolveHook(symbol, hookName, field.Type);
                    fields.Add(new SyncField
                    {
                        Field = field,
                        HookName = hookName,
                        Hook = hook,
                        IsNetList = isNetList,
                        ListElement = elementType,
                    });
                }
                else if (member is IMethodSymbol method)
                {
                    var command = GetAttr(method, CommandAttr);
                    var clientRpc = GetAttr(method, ClientRpcAttr);
                    var targetRpc = GetAttr(method, TargetRpcAttr);
                    var attrCount = (command != null ? 1 : 0) + (clientRpc != null ? 1 : 0) + (targetRpc != null ? 1 : 0);
                    if (attrCount != 1) continue;
                    if (method.IsStatic || method.IsGenericMethod || method.ReturnsVoid == false) continue;
                    var kind = command != null ? 0 : clientRpc != null ? 1 : 2;

                    var rpc = new RpcMethod { Method = method, Kind = kind };
                    var parameters = method.Parameters;
                    var hasConnection = parameters.Length > 0
                                        && parameters[parameters.Length - 1].Type.ToDisplayString().TrimEnd('?') == NetConnectionType;
                    rpc.HasConnectionParam = hasConnection;
                    var wireCount = hasConnection ? parameters.Length - 1 : parameters.Length;
                    for (var i = 0; i < wireCount; i++)
                    {
                        var pType = parameters[i].Type;
                        rpc.WireParams.Add(new RpcParam { Type = pType, Display = pType.ToDisplayString() });
                    }

                    rpcs.Add(rpc);
                }
            }

            if (fields.Count == 0 && rpcs.Count == 0) return;

            var isPartial = true;
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (!(reference.GetSyntax() is ClassDeclarationSyntax decl) || !decl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
                {
                    isPartial = false;
                    break;
                }
            }

            if (!isPartial)
            {
                Report(context, symbol, "NETSYNC001", $"{symbol.Name} 使用 NetSync 特性但未声明 partial，跳过源生成（回退反射）");
                return;
            }

            // 顺序必须与 NetMeta 反射路径一致：SyncVar 字段按名称序数；RPC 按 名称 -> 参数个数 -> Kind
            fields.Sort((a, b) => string.CompareOrdinal(a.Field.Name, b.Field.Name));
            rpcs.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.Method.Name, b.Method.Name);
                if (c != 0) return c;
                c = a.WireParams.Count.CompareTo(b.WireParams.Count);
                if (c != 0) return c;
                return a.Kind.CompareTo(b.Kind);
            });
            for (var i = 0; i < rpcs.Count; i++) rpcs[i].Id = i;

            var source = BuildSource(symbol, fields, rpcs, compilation);
            context.AddSource(HintName(symbol), SourceText.From(source, Encoding.UTF8));
        }

        private static void Report(GeneratorExecutionContext context, INamedTypeSymbol symbol, string id, string message)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(id, message, message, "NetSync", DiagnosticSeverity.Warning, true),
                symbol.Locations.FirstOrDefault() ?? Location.None));
        }

        private static string HintName(INamedTypeSymbol symbol)
        {
            var name = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty).Replace('.', '_').Replace('<', '_').Replace('>', '_');
            return name + ".NetSync.g.cs";
        }

        private static bool IsNetList(ITypeSymbol type, out ITypeSymbol elementType)
        {
            elementType = null;
            if (type is INamedTypeSymbol named
                && named.Name == "NetList"
                && named.ContainingNamespace != null
                && named.ContainingNamespace.ToDisplayString() == "NetSync"
                && named.TypeArguments.Length == 1)
            {
                elementType = named.TypeArguments[0];
                return true;
            }

            return false;
        }

        private static IMethodSymbol ResolveHook(INamedTypeSymbol type, string hookName, ITypeSymbol fieldType)
        {
            for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            {
                foreach (var member in t.GetMembers(hookName))
                {
                    if (!(member is IMethodSymbol method) || method.Parameters.Length != 2) continue;
                    if (method.DeclaredAccessibility == Accessibility.Private && !SymbolEqualityComparer.Default.Equals(t, type)) continue;
                    var p0 = method.Parameters[0].Type;
                    var p1 = method.Parameters[1].Type;
                    var matches = (SymbolEqualityComparer.Default.Equals(p0, fieldType) && SymbolEqualityComparer.Default.Equals(p1, fieldType))
                                  || (p0.SpecialType == SpecialType.System_Object && p1.SpecialType == SpecialType.System_Object);
                    if (!matches) continue;
                    return method;
                }
            }

            return null;
        }

        private static string Fq(ITypeSymbol type)
        {
            return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        private static bool IsPrimitive(ITypeSymbol type, out SpecialType st)
        {
            st = type.SpecialType;
            switch (st)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_Char:
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_String:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsEnum(ITypeSymbol type, out SpecialType underlying)
        {
            underlying = SpecialType.None;
            if (type.TypeKind != TypeKind.Enum) return false;
            var named = (INamedTypeSymbol)type;
            underlying = named.EnumUnderlyingType.SpecialType;
            return true;
        }

        private static string ReadCall(SpecialType st, string reader)
        {
            switch (st)
            {
                case SpecialType.System_Boolean: return reader + ".ReadBool()";
                case SpecialType.System_Byte: return reader + ".ReadByte()";
                case SpecialType.System_SByte: return reader + ".ReadSByte()";
                case SpecialType.System_Int16: return reader + ".ReadShort()";
                case SpecialType.System_UInt16: return reader + ".ReadUShort()";
                case SpecialType.System_Char: return "(char)" + reader + ".ReadUShort()";
                case SpecialType.System_Int32: return reader + ".ReadInt()";
                case SpecialType.System_UInt32: return reader + ".ReadUInt()";
                case SpecialType.System_Int64: return reader + ".ReadLong()";
                case SpecialType.System_UInt64: return reader + ".ReadULong()";
                case SpecialType.System_Single: return reader + ".ReadFloat()";
                case SpecialType.System_Double: return reader + ".ReadDouble()";
                case SpecialType.System_String: return reader + ".ReadString()";
                default: return null;
            }
        }

        private static string WriteCall(SpecialType st, string writer, string expr)
        {
            switch (st)
            {
                case SpecialType.System_Boolean: return writer + ".WriteBool(" + expr + ");";
                case SpecialType.System_Byte: return writer + ".WriteByte(" + expr + ");";
                case SpecialType.System_SByte: return writer + ".WriteSByte(" + expr + ");";
                case SpecialType.System_Int16: return writer + ".WriteShort(" + expr + ");";
                case SpecialType.System_UInt16: return writer + ".WriteUShort(" + expr + ");";
                case SpecialType.System_Char: return writer + ".WriteUShort((ushort)(" + expr + "));";
                case SpecialType.System_Int32: return writer + ".WriteInt(" + expr + ");";
                case SpecialType.System_UInt32: return writer + ".WriteUInt(" + expr + ");";
                case SpecialType.System_Int64: return writer + ".WriteLong(" + expr + ");";
                case SpecialType.System_UInt64: return writer + ".WriteULong(" + expr + ");";
                case SpecialType.System_Single: return writer + ".WriteFloat(" + expr + ");";
                case SpecialType.System_Double: return writer + ".WriteDouble(" + expr + ");";
                case SpecialType.System_String: return writer + ".WriteString(" + expr + ");";
                default: return null;
            }
        }

        private static string UnderlyingName(SpecialType st)
        {
            switch (st)
            {
                case SpecialType.System_Boolean: return "bool";
                case SpecialType.System_Char: return "char";
                case SpecialType.System_SByte: return "sbyte";
                case SpecialType.System_Byte: return "byte";
                case SpecialType.System_Int16: return "short";
                case SpecialType.System_UInt16: return "ushort";
                case SpecialType.System_Int32: return "int";
                case SpecialType.System_UInt32: return "uint";
                case SpecialType.System_Int64: return "long";
                case SpecialType.System_UInt64: return "ulong";
                default: return null;
            }
        }

        private static string ReadExpr(ITypeSymbol type, string reader)
        {
            if (IsPrimitive(type, out var st)) return ReadCall(st, reader);
            if (IsEnum(type, out var underlying))
            {
                return "(" + Fq(type) + ")" + ReadCall(underlying, reader);
            }

            var fq = Fq(type);
            return "(" + fq + ")global::NetSync.NetSerializer.Read(" + reader + ", typeof(" + fq + "))";
        }

        private static string WriteStmt(ITypeSymbol type, string writer, string expr)
        {
            if (IsPrimitive(type, out var st)) return WriteCall(st, writer, expr);
            if (IsEnum(type, out var underlying))
            {
                var name = UnderlyingName(underlying);
                return WriteCall(underlying, writer, "(" + name + ")(" + expr + ")");
            }

            var fq = Fq(type);
            return "global::NetSync.NetSerializer.Write(" + writer + ", " + expr + ", typeof(" + fq + "));";
        }

        private static bool IsSimpleEquality(ITypeSymbol type)
        {
            if (IsEnum(type, out _)) return true;
            if (IsPrimitive(type, out var st)) return st != SpecialType.System_Char;
            return false;
        }

        private static string EqExpr(ITypeSymbol type, string a, string b)
        {
            if (IsSimpleEquality(type)) return "(" + a + " == " + b + ")";
            return "global::System.Collections.Generic.EqualityComparer<" + Fq(type) + ">.Default.Equals(" + a + ", " + b + ")";
        }

        // ---------------- 内联序列化（与 NetSerializer 线格式逐字节一致，零装箱/零反射） ----------------

        private static bool HasNetSerializable(ITypeSymbol type)
        {
            foreach (var iface in type.AllInterfaces)
            {
                if (iface.ToDisplayString() == "NetSync.INetSerializable") return true;
            }

            return false;
        }

        private static bool IsAccessibleField(IFieldSymbol f, Compilation compilation)
        {
            if (f.DeclaredAccessibility == Accessibility.Public) return true;
            if (f.DeclaredAccessibility == Accessibility.Internal || f.DeclaredAccessibility == Accessibility.ProtectedOrInternal)
            {
                return SymbolEqualityComparer.Default.Equals(f.ContainingAssembly, compilation.Assembly);
            }

            return false;
        }

        private static bool TryGetInlineFields(ITypeSymbol type, Compilation compilation, out List<IFieldSymbol> result)
        {
            result = new List<IFieldSymbol>();
            if (type.TypeKind != TypeKind.Struct && type.TypeKind != TypeKind.Class) return false;
            if (type is INamedTypeSymbol nt)
            {
                if (nt.Name == "NetList" && nt.ContainingNamespace != null && nt.ContainingNamespace.ToDisplayString() == "NetSync") return false;
                if (nt.IsGenericType && nt.Name == "List") return false;
                if (type.TypeKind == TypeKind.Class)
                {
                    if (nt.SpecialType == SpecialType.System_Object || nt.SpecialType == SpecialType.System_String) return false;
                    var hasCtor = false;
                    foreach (var c in nt.InstanceConstructors)
                    {
                        if (c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public)
                        {
                            hasCtor = true;
                            break;
                        }
                    }

                    if (!hasCtor) return false;
                }
            }

            for (var t = type; t != null && t.SpecialType != SpecialType.System_Object && t.SpecialType != SpecialType.System_ValueType; t = t.BaseType)
            {
                foreach (var m in t.GetMembers().OfType<IFieldSymbol>())
                {
                    if (m.IsStatic || m.IsConst || m.IsReadOnly || m.IsImplicitlyDeclared) continue;
                    if (m.Name.IndexOf('<') >= 0) continue;
                    if (!IsAccessibleField(m, compilation)) return false;
                    result.Add(m);
                }
            }

            result.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.Name, b.Name);
                return c != 0 ? c : string.CompareOrdinal(a.ContainingType.ToDisplayString(), b.ContainingType.ToDisplayString());
            });
            return result.Count > 0;
        }

        private static bool CanInline(ITypeSymbol type, Compilation compilation, int depth)
        {
            if (depth > 4) return false;
            if (IsPrimitive(type, out _) || IsEnum(type, out _)) return true;
            if (type.TypeKind != TypeKind.Struct && type.TypeKind != TypeKind.Class) return false;
            if (type.IsRecord) return false;
            if (HasNetSerializable(type)) return false;
            if (!TryGetInlineFields(type, compilation, out var fields)) return false;
            foreach (var f in fields)
            {
                if (!CanInline(f.Type, compilation, depth + 1)) return false;
            }

            return true;
        }

        private static bool TryEmitWrite(StringBuilder sb, ITypeSymbol type, string writer, string expr, string indent, int depth, Compilation compilation, ref int temp)
        {
            if (IsPrimitive(type, out var st))
            {
                sb.AppendLine(indent + WriteCall(st, writer, expr));
                return true;
            }

            if (IsEnum(type, out var underlying))
            {
                sb.AppendLine(indent + WriteCall(underlying, writer, "(" + UnderlyingName(underlying) + ")(" + expr + ")"));
                return true;
            }

            if (!CanInline(type, compilation, depth) || !TryGetInlineFields(type, compilation, out var fields))
            {
                return false;
            }

            var v = "__ns_v" + (temp++);
            sb.AppendLine(indent + "{");
            sb.AppendLine(indent + "    var " + v + " = " + expr + ";");
            if (type.IsValueType)
            {
                foreach (var f in fields)
                {
                    if (!TryEmitWrite(sb, f.Type, writer, v + "." + f.Name, indent + "    ", depth + 1, compilation, ref temp)) return false;
                }
            }
            else
            {
                sb.AppendLine(indent + "    if (" + v + " == null) { " + writer + ".WriteBool(false); }");
                sb.AppendLine(indent + "    else");
                sb.AppendLine(indent + "    {");
                sb.AppendLine(indent + "        " + writer + ".WriteBool(true);");
                foreach (var f in fields)
                {
                    if (!TryEmitWrite(sb, f.Type, writer, v + "." + f.Name, indent + "        ", depth + 1, compilation, ref temp)) return false;
                }

                sb.AppendLine(indent + "    }");
            }

            sb.AppendLine(indent + "}");
            return true;
        }

        private static bool TryEmitRead(StringBuilder sb, ITypeSymbol type, string reader, string indent, int depth, Compilation compilation, ref int temp, out string resultVar)
        {
            if (IsPrimitive(type, out var st))
            {
                resultVar = "__ns_r" + (temp++);
                sb.AppendLine(indent + "var " + resultVar + " = " + ReadCall(st, reader) + ";");
                return true;
            }

            if (IsEnum(type, out var underlying))
            {
                resultVar = "__ns_r" + (temp++);
                sb.AppendLine(indent + "var " + resultVar + " = (" + Fq(type) + ")" + ReadCall(underlying, reader) + ";");
                return true;
            }

            if (!CanInline(type, compilation, depth) || !TryGetInlineFields(type, compilation, out var fields))
            {
                resultVar = null;
                return false;
            }

            var v = "__ns_r" + (temp++);
            resultVar = v;
            if (type.IsValueType)
            {
                sb.AppendLine(indent + "var " + v + " = new " + Fq(type) + "();");
                foreach (var f in fields)
                {
                    if (!TryEmitRead(sb, f.Type, reader, indent, depth + 1, compilation, ref temp, out var fv)) return false;
                    sb.AppendLine(indent + v + "." + f.Name + " = " + fv + ";");
                }
            }
            else
            {
                sb.AppendLine(indent + Fq(type) + " " + v + ";");
                sb.AppendLine(indent + "if (!" + reader + ".ReadBool()) " + v + " = null;");
                sb.AppendLine(indent + "else");
                sb.AppendLine(indent + "{");
                sb.AppendLine(indent + "    " + v + " = new " + Fq(type) + "();");
                foreach (var f in fields)
                {
                    if (!TryEmitRead(sb, f.Type, reader, indent + "    ", depth + 1, compilation, ref temp, out var fv)) return false;
                    sb.AppendLine(indent + "    " + v + "." + f.Name + " = " + fv + ";");
                }

                sb.AppendLine(indent + "}");
            }

            return true;
        }

        private static string EmitReadVar(StringBuilder sb, ITypeSymbol type, string reader, string indent, Compilation compilation, ref int temp)
        {
            if (TryEmitRead(sb, type, reader, indent, 0, compilation, ref temp, out var existing)) return existing;
            var name = "__ns_r" + (temp++);
            var fq = Fq(type);
            sb.AppendLine(indent + "var " + name + " = (" + fq + ")global::NetSync.NetSerializer.Read(" + reader + ", typeof(" + fq + "));");
            return name;
        }

        private static void EmitWriteValue(StringBuilder sb, ITypeSymbol type, string writer, string expr, string indent, Compilation compilation, ref int temp)
        {
            if (TryEmitWrite(sb, type, writer, expr, indent, 0, compilation, ref temp)) return;
            sb.AppendLine(indent + WriteStmt(type, writer, expr));
        }

        private static void EmitNetListWrite(StringBuilder sb, SyncField f, string indent, Compilation compilation, ref int temp)
        {
            var fieldRef = "this." + f.Field.Name;
            if (!CanInline(f.ListElement, compilation, 0))
            {
                sb.AppendLine(indent + WriteStmt(f.Field.Type, "writer", fieldRef));
                return;
            }

            sb.AppendLine(indent + "{");
            sb.AppendLine(indent + "    var __ns_list = " + fieldRef + ";");
            sb.AppendLine(indent + "    writer.WriteInt(__ns_list.Count);");
            sb.AppendLine(indent + "    for (var __ns_i = 0; __ns_i < __ns_list.Count; __ns_i++)");
            sb.AppendLine(indent + "    {");
            EmitWriteValue(sb, f.ListElement, "writer", "__ns_list[__ns_i]", indent + "        ", compilation, ref temp);
            sb.AppendLine(indent + "    }");
            sb.AppendLine(indent + "}");
        }

        private static void EmitNetListRead(StringBuilder sb, SyncField f, string indent, Compilation compilation, ref int temp)
        {
            var listFq = Fq(f.Field.Type);
            if (!CanInline(f.ListElement, compilation, 0))
            {
                sb.AppendLine(indent + "var __ns_new = (" + listFq + ")global::NetSync.NetSerializer.Read(reader, typeof(" + listFq + "));");
                return;
            }

            sb.AppendLine(indent + "var __ns_new = new " + listFq + "();");
            sb.AppendLine(indent + "var __ns_count = reader.ReadInt();");
            sb.AppendLine(indent + "if (__ns_count < 0) __ns_new = null;");
            sb.AppendLine(indent + "else");
            sb.AppendLine(indent + "{");
            sb.AppendLine(indent + "    for (var __ns_i = 0; __ns_i < __ns_count; __ns_i++)");
            sb.AppendLine(indent + "    {");
            var elem = EmitReadVar(sb, f.ListElement, "reader", indent + "        ", compilation, ref temp);
            sb.AppendLine(indent + "        __ns_new.Add(" + elem + ");");
            sb.AppendLine(indent + "    }");
            sb.AppendLine(indent + "}");
        }

        private static string BuildSource(INamedTypeSymbol symbol, List<SyncField> fields, List<RpcMethod> rpcs, Compilation compilation)
        {
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/>");
            sb.AppendLine("#nullable disable");
            var ns = symbol.ContainingNamespace;
            var hasNamespace = ns != null && !ns.IsGlobalNamespace;
            var indent = string.Empty;
            if (hasNamespace)
            {
                sb.Append("namespace ").Append(ns.ToDisplayString()).AppendLine();
                sb.AppendLine("{");
                indent = "    ";
            }

            AppendTypeOpen(sb, symbol, indent, "global::NetSync.INetSyncGenerated");
            var body = indent + "    ";
            var temp = 0;

            // 1) NetWriteSyncVars
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetWriteSyncVars(global::NetSync.NetWriter writer)");
            sb.Append(body).AppendLine("{");
            foreach (var f in fields)
            {
                if (f.IsNetList)
                {
                    EmitNetListWrite(sb, f, body + "    ", compilation, ref temp);
                }
                else
                {
                    EmitWriteValue(sb, f.Field.Type, "writer", "this." + f.Field.Name, body + "    ", compilation, ref temp);
                }
            }

            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 2) NetApplySyncVars
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetApplySyncVars(global::NetSync.NetReader reader)");
            sb.Append(body).AppendLine("{");
            foreach (var f in fields)
            {
                var fieldRef = "this." + f.Field.Name;
                if (f.IsNetList)
                {
                    var listFq = Fq(f.Field.Type);
                    var elemFq = Fq(f.ListElement);
                    sb.AppendLine(body + "    {");
                    EmitNetListRead(sb, f, body + "        ", compilation, ref temp);
                    sb.AppendLine(body + "        if (__ns_new != null)");
                    sb.AppendLine(body + "        {");
                    if (f.Hook != null)
                    {
                        sb.AppendLine(body + "            var __ns_old = new " + listFq + "();");
                        sb.AppendLine(body + "            for (var __ns_i = 0; __ns_i < " + fieldRef + ".Count; __ns_i++) __ns_old.Add(" + fieldRef + "[__ns_i]);");
                        sb.AppendLine(body + "            var __ns_same = __ns_old.Count == __ns_new.Count;");
                        sb.AppendLine(body + "            if (__ns_same)");
                        sb.AppendLine(body + "            {");
                        sb.AppendLine(body + "                for (var __ns_i = 0; __ns_i < __ns_old.Count; __ns_i++)");
                        sb.AppendLine(body + "                {");
                        sb.AppendLine(body + "                    if (!global::System.Collections.Generic.EqualityComparer<" + elemFq + ">.Default.Equals(__ns_old[__ns_i], __ns_new[__ns_i])) { __ns_same = false; break; }");
                        sb.AppendLine(body + "                }");
                        sb.AppendLine(body + "            }");
                        sb.AppendLine(body + "            if (!__ns_same)");
                        sb.AppendLine(body + "            {");
                        sb.AppendLine(body + "                " + fieldRef + ".Clear();");
                        sb.AppendLine(body + "                for (var __ns_i = 0; __ns_i < __ns_new.Count; __ns_i++) " + fieldRef + ".Add(__ns_new[__ns_i]);");
                        sb.AppendLine(body + "                " + "this." + f.HookName + "(__ns_old, " + fieldRef + ");");
                        sb.AppendLine(body + "            }");
                    }
                    else
                    {
                        sb.AppendLine(body + "            " + fieldRef + ".Clear();");
                        sb.AppendLine(body + "            for (var __ns_i = 0; __ns_i < __ns_new.Count; __ns_i++) " + fieldRef + ".Add(__ns_new[__ns_i]);");
                    }

                    sb.AppendLine(body + "        }");
                    sb.AppendLine(body + "    }");
                }
                else if (f.Hook != null)
                {
                    sb.AppendLine(body + "    {");
                    sb.AppendLine(body + "        var __ns_old = " + fieldRef + ";");
                    var newVar = EmitReadVar(sb, f.Field.Type, "reader", body + "        ", compilation, ref temp);
                    sb.AppendLine(body + "        if (!" + EqExpr(f.Field.Type, "__ns_old", newVar) + ")");
                    sb.AppendLine(body + "        {");
                    sb.AppendLine(body + "            " + fieldRef + " = " + newVar + ";");
                    sb.AppendLine(body + "            " + "this." + f.HookName + "(__ns_old, " + newVar + ");");
                    sb.AppendLine(body + "        }");
                    sb.AppendLine(body + "    }");
                }
                else
                {
                    sb.AppendLine(body + "    {");
                    var newVar = EmitReadVar(sb, f.Field.Type, "reader", body + "        ", compilation, ref temp);
                    sb.AppendLine(body + "        " + fieldRef + " = " + newVar + ";");
                    sb.AppendLine(body + "    }");
                }
            }

            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 3) NetInvokeLocalSyncHooks
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetInvokeLocalSyncHooks(global::NetSync.NetReader previousState)");
            sb.Append(body).AppendLine("{");
            var anyHook = fields.Any(f => f.Hook != null);
            if (anyHook)
            {
                foreach (var f in fields)
                {
                    var fieldRef = "this." + f.Field.Name;
                    if (f.IsNetList)
                    {
                        var listFq = Fq(f.Field.Type);
                        var elemFq = Fq(f.ListElement);
                        sb.AppendLine(body + "    {");
                        sb.AppendLine(body + "        var __ns_old = (" + listFq + ")global::NetSync.NetSerializer.Read(previousState, typeof(" + listFq + "));");
                        if (f.Hook != null)
                        {
                            sb.AppendLine(body + "        if (__ns_old != null)");
                            sb.AppendLine(body + "        {");
                            sb.AppendLine(body + "            var __ns_same = __ns_old.Count == " + fieldRef + ".Count;");
                            sb.AppendLine(body + "            if (__ns_same)");
                            sb.AppendLine(body + "            {");
                            sb.AppendLine(body + "                for (var __ns_i = 0; __ns_i < __ns_old.Count; __ns_i++)");
                            sb.AppendLine(body + "                {");
                            sb.AppendLine(body + "                    if (!global::System.Collections.Generic.EqualityComparer<" + elemFq + ">.Default.Equals(__ns_old[__ns_i], " + fieldRef + "[__ns_i])) { __ns_same = false; break; }");
                            sb.AppendLine(body + "                }");
                            sb.AppendLine(body + "            }");
                            sb.AppendLine(body + "            if (!__ns_same) " + "this." + f.HookName + "(__ns_old, " + fieldRef + ");");
                            sb.AppendLine(body + "        }");
                        }

                        sb.AppendLine(body + "    }");
                    }
                    else if (f.Hook != null)
                    {
                        sb.AppendLine(body + "    {");
                        sb.AppendLine(body + "        var __ns_old = " + ReadExpr(f.Field.Type, "previousState") + ";");
                        sb.AppendLine(body + "        if (!" + EqExpr(f.Field.Type, "__ns_old", fieldRef) + ") " + "this." + f.HookName + "(__ns_old, " + fieldRef + ");");
                        sb.AppendLine(body + "    }");
                    }
                    else
                    {
                        sb.AppendLine(body + "    _ = " + ReadExpr(f.Field.Type, "previousState") + ";");
                    }
                }
            }

            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 4) NetWriteRpcArgs
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetWriteRpcArgs(global::NetSync.NetWriter writer, int methodId, object[] args)");
            sb.Append(body).AppendLine("{");
            sb.Append(body).AppendLine("    if (args == null) args = global::System.Array.Empty<object>();");
            sb.Append(body).AppendLine("    switch (methodId)");
            sb.Append(body).AppendLine("    {");
            foreach (var rpc in rpcs)
            {
                sb.Append(body).AppendLine("        case " + rpc.Id + ":");
                sb.Append(body).AppendLine("            if (args.Length != " + rpc.WireParams.Count + ") throw new global::System.ArgumentException(\"RPC " + rpc.Method.Name + " arg count mismatch\");");
                for (var i = 0; i < rpc.WireParams.Count; i++)
                {
                    var p = rpc.WireParams[i];
                    var cast = "((" + Fq(p.Type) + ")args[" + i + "])";
                    EmitWriteValue(sb, p.Type, "writer", cast, body + "            ", compilation, ref temp);
                }

                sb.Append(body).AppendLine("            break;");
            }

            sb.Append(body).AppendLine("        default: throw new global::System.ArgumentException(\"unknown rpc method id \" + methodId);");
            sb.Append(body).AppendLine("    }");
            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 5) NetReadRpcArgs
            sb.Append(body).AppendLine("object[] global::NetSync.INetSyncGenerated.NetReadRpcArgs(global::NetSync.NetReader reader, int methodId)");
            sb.Append(body).AppendLine("{");
            sb.Append(body).AppendLine("    switch (methodId)");
            sb.Append(body).AppendLine("    {");
            foreach (var rpc in rpcs)
            {
                sb.Append(body).AppendLine("        case " + rpc.Id + ":");
                sb.Append(body).AppendLine("        {");
                var names = new List<string>();
                for (var i = 0; i < rpc.WireParams.Count; i++)
                {
                    names.Add(EmitReadVar(sb, rpc.WireParams[i].Type, "reader", body + "            ", compilation, ref temp));
                }

                sb.AppendLine(body + "            return new object[] { " + string.Join(", ", names) + " };");
                sb.Append(body).AppendLine("        }");
            }

            sb.Append(body).AppendLine("        default: throw new global::System.ArgumentException(\"unknown rpc method id \" + methodId);");
            sb.Append(body).AppendLine("    }");
            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 6) NetInvokeRpc
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetInvokeRpc(int methodId, object[] args, global::NetSync.NetConnection sender)");
            sb.Append(body).AppendLine("{");
            sb.Append(body).AppendLine("    if (args == null) args = global::System.Array.Empty<object>();");
            sb.Append(body).AppendLine("    switch (methodId)");
            sb.Append(body).AppendLine("    {");
            foreach (var rpc in rpcs)
            {
                sb.Append(body).AppendLine("        case " + rpc.Id + ":");
                var callArgs = new List<string>();
                for (var i = 0; i < rpc.WireParams.Count; i++)
                {
                    callArgs.Add("((" + Fq(rpc.WireParams[i].Type) + ")args[" + i + "])");
                }

                if (rpc.HasConnectionParam) callArgs.Add("sender");
                sb.AppendLine(body + "            this." + rpc.Method.Name + "(" + string.Join(", ", callArgs) + ");");
                sb.Append(body).AppendLine("            break;");
            }

            sb.Append(body).AppendLine("        default: throw new global::System.ArgumentException(\"unknown rpc method id \" + methodId);");
            sb.Append(body).AppendLine("    }");
            sb.Append(body).AppendLine("}");
            sb.AppendLine();

            // 7) NetReadAndInvokeRpc（零分配接收路径：直接读参数直接调用，不建 object[]）
            sb.Append(body).AppendLine("void global::NetSync.INetSyncGenerated.NetReadAndInvokeRpc(global::NetSync.NetReader reader, int methodId, global::NetSync.NetConnection sender)");
            sb.Append(body).AppendLine("{");
            sb.Append(body).AppendLine("    switch (methodId)");
            sb.Append(body).AppendLine("    {");
            foreach (var rpc in rpcs)
            {
                sb.Append(body).AppendLine("        case " + rpc.Id + ":");
                sb.Append(body).AppendLine("        {");
                var varNames = new List<string>();
                for (var i = 0; i < rpc.WireParams.Count; i++)
                {
                    varNames.Add(EmitReadVar(sb, rpc.WireParams[i].Type, "reader", body + "            ", compilation, ref temp));
                }

                if (rpc.HasConnectionParam) varNames.Add("sender");
                sb.AppendLine(body + "            this." + rpc.Method.Name + "(" + string.Join(", ", varNames) + ");");
                sb.Append(body).AppendLine("            break;");
                sb.Append(body).AppendLine("        }");
            }

            sb.Append(body).AppendLine("        default: throw new global::System.ArgumentException(\"unknown rpc method id \" + methodId);");
            sb.Append(body).AppendLine("    }");
            sb.Append(body).AppendLine("}");

            sb.Append(indent).AppendLine("}");
            if (hasNamespace) sb.AppendLine("}");
            return sb.ToString();
        }

        private static void AppendTypeOpen(StringBuilder sb, INamedTypeSymbol symbol, string indent, string interfaces)
        {
            var chain = new List<INamedTypeSymbol>();
            for (var t = symbol; t != null && t.ContainingType != null; t = t.ContainingType) chain.Insert(0, t.ContainingType);
            var currentIndent = indent;
            foreach (var outer in chain)
            {
                sb.Append(currentIndent).Append(AccessibilityKeyword(outer)).Append(" partial class ").Append(outer.Name).AppendLine();
                sb.Append(currentIndent).AppendLine("{");
                currentIndent += "    ";
            }

            sb.Append(currentIndent).Append(AccessibilityKeyword(symbol)).Append(" partial class ").Append(symbol.Name);
            if (!string.IsNullOrEmpty(interfaces)) sb.Append(" : ").Append(interfaces);
            sb.AppendLine();
            sb.Append(currentIndent).AppendLine("{");
        }

        private static string AccessibilityKeyword(INamedTypeSymbol symbol)
        {
            switch (symbol.DeclaredAccessibility)
            {
                case Accessibility.Public: return "public";
                case Accessibility.Internal: return "internal";
                case Accessibility.Protected: return "protected";
                case Accessibility.Private: return "private";
                case Accessibility.ProtectedOrInternal: return "protected internal";
                case Accessibility.ProtectedAndInternal: return "private protected";
                default: return "internal";
            }
        }
    }
}
