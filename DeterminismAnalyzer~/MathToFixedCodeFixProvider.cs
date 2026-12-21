#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetSync.Determinism.Analyzer
{
    /// <summary>
    /// NSD002 自动修复：把 System.Math / MathF 的确定性可用调用替换为 NetSync.Determinism.FixedMath 对应成员。
    /// 仅处理 FixedMath 已提供同名成员的调用（Sqrt/Abs/Min/Max/Sign/Floor/Round/Ceiling/Sin/Cos/Tan/Atan/Atan2/Asin/Acos）及 Math.PI。
    /// </summary>
    [ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MathToFixedCodeFixProvider))]
    [Shared]
    public sealed class MathToFixedCodeFixProvider : CodeFixProvider
    {
        private const string FixedMathPrefix = "global::NetSync.Determinism.FixedMath.";

        private static readonly HashSet<string> SupportedMembers = new HashSet<string>(StringComparer.Ordinal)
        {
            "Sqrt", "Abs", "Min", "Max", "Sign",
            "Floor", "Round", "Ceiling",
            "Sin", "Cos", "Tan", "Atan", "Atan2", "Asin", "Acos",
        };

        public override ImmutableArray<string> FixableDiagnosticIds =>
            ImmutableArray.Create(DeterminismAnalyzer.Nsd002.Id);

        public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
            if (root == null) return;
            var semanticModel = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
            if (semanticModel == null) return;

            foreach (var diagnostic in context.Diagnostics)
            {
                if (diagnostic.Id != DeterminismAnalyzer.Nsd002.Id) continue;
                var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);

                var invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>(n => n.IsKind(SyntaxKind.InvocationExpression));
                if (invocation != null && TryGetMathMember(semanticModel, invocation, context.CancellationToken, out var memberName) && SupportedMembers.Contains(memberName))
                {
                    var fixedInvocation = invocation.WithExpression(
                        SyntaxFactory.ParseExpression(FixedMathPrefix + memberName).WithTriviaFrom(invocation.Expression));
                    var diagnosticLocal = diagnostic;
                    var docLocal = context.Document;
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            $"改用 FixedMath.{memberName}",
                            ct => ReplaceNodeAsync(docLocal, invocation, fixedInvocation, ct),
                            equivalenceKey: "NSD002.MathToFixedMath." + memberName),
                        diagnosticLocal);
                    continue;
                }

                var memberAccess = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
                if (memberAccess != null && TryGetMathProperty(semanticModel, memberAccess, context.CancellationToken, out var propertyName))
                {
                    var mapped = propertyName == "PI" ? "Pi" : null;
                    if (mapped == null) continue;
                    var fixedExpr = SyntaxFactory.ParseExpression(FixedMathPrefix + mapped).WithTriviaFrom(memberAccess);
                    var diagnosticLocal = diagnostic;
                    var docLocal = context.Document;
                    context.RegisterCodeFix(
                        CodeAction.Create(
                            $"改用 FixedMath.{mapped}",
                            ct => ReplaceNodeAsync(docLocal, memberAccess, fixedExpr, ct),
                            equivalenceKey: "NSD002.MathToFixedMath." + mapped),
                        diagnosticLocal);
                }
            }
        }

        private static bool TryGetMathMember(SemanticModel model, InvocationExpressionSyntax invocation, CancellationToken ct, out string memberName)
        {
            memberName = string.Empty;
            var symbol = model.GetSymbolInfo(invocation, ct).Symbol as IMethodSymbol;
            if (symbol == null) return false;
            var container = symbol.ContainingType?.ToDisplayString();
            if (container != "System.Math" && container != "System.MathF") return false;
            memberName = symbol.Name;
            return true;
        }

        private static bool TryGetMathProperty(SemanticModel model, MemberAccessExpressionSyntax memberAccess, CancellationToken ct, out string propertyName)
        {
            propertyName = string.Empty;
            var symbol = model.GetSymbolInfo(memberAccess, ct).Symbol;
            if (symbol == null) return false;
            ITypeSymbol? container = null;
            if (symbol is IPropertySymbol property)
            {
                container = property.ContainingType;
                propertyName = property.Name;
            }
            else if (symbol is IFieldSymbol field)
            {
                container = field.ContainingType;
                propertyName = field.Name;
            }

            if (container == null) return false;
            var containerName = container.ToDisplayString();
            return containerName == "System.Math" || containerName == "System.MathF";
        }

        private static async Task<Document> ReplaceNodeAsync(Document document, SyntaxNode oldNode, SyntaxNode newNode, CancellationToken ct)
        {
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            if (root == null) return document;
            return document.WithSyntaxRoot(root.ReplaceNode(oldNode, newNode));
        }
    }
}
