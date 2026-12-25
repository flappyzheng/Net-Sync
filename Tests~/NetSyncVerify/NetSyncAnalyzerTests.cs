#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using NetSync;
using NetSync.Determinism;
using NetSync.Determinism.Analyzer;
using NetSync.SourceGenerator;

namespace NetSyncVerify
{
    public static class NetSyncAnalyzerTests
    {
        private static void Check(bool condition, string name) => Program.Check(condition, name);

        private static List<MetadataReference> BuildReferences()
        {
            var references = new List<MetadataReference>();
            var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
            foreach (var path in tpa.Split(System.IO.Path.PathSeparator))
            {
                if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                {
                    references.Add(MetadataReference.CreateFromFile(path));
                }
            }

            // NetSync 核心（含 attribute / Fix64 / Determinism）编译在 Verify 程序集本身
            var selfLocation = typeof(SyncVarAttribute).Assembly.Location;
            if (!string.IsNullOrEmpty(selfLocation))
            {
                references.Add(MetadataReference.CreateFromFile(selfLocation));
            }

            return references;
        }

        private static List<Diagnostic> RunUsageAnalyzer(string source, string? filePath = null, string? extraSource = null)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var trees = new List<SyntaxTree>
            {
                CSharpSyntaxTree.ParseText(source, parseOptions, path: filePath ?? "Test.cs"),
            };
            if (extraSource != null)
            {
                trees.Add(CSharpSyntaxTree.ParseText(extraSource, parseOptions, path: "Extra.cs"));
            }

            var compilation = CSharpCompilation.Create(
                "UsageTest",
                trees,
                BuildReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var compileErrors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (compileErrors.Count > 0)
            {
                Console.WriteLine("UsageTest compile errors: " + string.Join(" | ", compileErrors.Select(d => d.ToString())));
            }

            var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new NetSyncUsageAnalyzer()));
            var result = withAnalyzers.GetAnalyzerDiagnosticsAsync().Result;
            return result.Where(d => d.Id.StartsWith("NETSYNC1", StringComparison.Ordinal)).ToList();
        }

        private static void TestUsageAnalyzer_SyncVarEntityRefs()
        {
            var diags = RunUsageAnalyzer(@"
using NetSync;
public class Player : NetworkBehaviour
{
    [SyncVar] public UnityEngine.GameObject Go;
    [SyncVar] public NetworkBehaviour Other;
    [SyncVar] public NetList<NetworkBehaviour> Others = new NetList<NetworkBehaviour>();
    [SyncVar] public int Ok;

    [Command] public void CmdA(NetworkBehaviour target, int ok) { }
    [ClientRpc] public NetworkBehaviour RpcB() { return null; }
    [TargetRpc] public void RpcOk(int x, string s) { }
    [Command] public void CmdOk(int x, string s) { }
}", extraSource: @"
namespace NetSync { public class NetworkBehaviour { } public class NetworkIdentity { } }
namespace UnityEngine { public class GameObject { } public class MonoBehaviour { } }");

            Check(diags.Count(d => d.Id == "NETSYNC101") == 3, "NETSYNC101 flags SyncVar entity/UnityEngine refs incl generic arg");
            Check(diags.Where(d => d.Id == "NETSYNC101").All(d => d.Severity == DiagnosticSeverity.Error), "NETSYNC101 severity Error");
            Check(diags.Count(d => d.Id == "NETSYNC102") == 2, "NETSYNC102 flags RPC param and return entity refs");
            Check(diags.Where(d => d.Id == "NETSYNC102").All(d => d.Severity == DiagnosticSeverity.Error), "NETSYNC102 severity Error");
            Check(diags.Any(d => d.Id == "NETSYNC102" && d.GetMessage().Contains("CmdA")), "NETSYNC102 reports Command method name");
            Check(diags.Any(d => d.Id == "NETSYNC102" && d.GetMessage().Contains("RpcB")), "NETSYNC102 reports ClientRpc return");
        }

        private static void TestUsageAnalyzer_CoreForbidUnityEngine()
        {
            var bad = RunUsageAnalyzer(@"
using UnityEngine;
public class CoreBad
{
    public GameObject Go;
}
namespace UnityEngine { public class GameObject { } }",
                filePath: "F:/pkg/NetSync/Runtime/Core/Bad.cs");
            Check(bad.Count(d => d.Id == "NETSYNC103") >= 1, "NETSYNC103 flags using UnityEngine in Runtime/Core");
            Check(bad.Where(d => d.Id == "NETSYNC103").All(d => d.Severity == DiagnosticSeverity.Error), "NETSYNC103 severity Error");

            var qualified = RunUsageAnalyzer(@"
public class CoreBad2
{
    public UnityEngine.GameObject Go;
}
namespace UnityEngine { public class GameObject { } }",
                filePath: "F:/pkg/NetSync/Runtime/Core/Bad2.cs");
            Check(qualified.Count(d => d.Id == "NETSYNC103") >= 1, "NETSYNC103 flags qualified UnityEngine type in Runtime/Core");

            var cleanCore = RunUsageAnalyzer(@"
public class CoreOk { public int X; }",
                filePath: "F:/pkg/NetSync/Runtime/Core/Ok.cs");
            Check(cleanCore.Count(d => d.Id == "NETSYNC103") == 0, "NETSYNC103 clean for pure C# Core file");

            var unityLayer = RunUsageAnalyzer(@"
using UnityEngine;
public class UnityOk
{
    public GameObject Go;
}
namespace UnityEngine { public class GameObject { } }",
                filePath: "F:/pkg/NetSync/Runtime/Unity/Ok.cs");
            Check(unityLayer.Count(d => d.Id == "NETSYNC103") == 0, "NETSYNC103 allows UnityEngine outside Runtime/Core");

            var thirdParty = RunUsageAnalyzer(@"
using UnityEngine;
public class FancyCell
{
    public GameObject Go;
}
namespace UnityEngine { public class GameObject { } }",
                filePath: "Assets/Plugins/FancyScrollView/Sources/Runtime/Core/FancyCell.cs");
            Check(thirdParty.Count(d => d.Id == "NETSYNC103") == 0, "NETSYNC103 does not flag third-party Assets/.../Runtime/Core");

            var packageCache = RunUsageAnalyzer(@"
using UnityEngine;
public class PackageBad { public GameObject Go; }
namespace UnityEngine { public class GameObject { } }",
                filePath: "F:/proj/Library/PackageCache/com.netsync.framework@f5618a8e03/Runtime/Core/Bad.cs");
            Check(packageCache.Count(d => d.Id == "NETSYNC103") >= 1, "NETSYNC103 flags UPM PackageCache com.netsync.framework Runtime/Core");

            var hyphenRepo = RunUsageAnalyzer(@"
using UnityEngine;
public class HyphenBad { public GameObject Go; }
namespace UnityEngine { public class GameObject { } }",
                filePath: "F:/work/Net-Sync/Runtime/Core/Bad.cs");
            Check(hyphenRepo.Count(d => d.Id == "NETSYNC103") >= 1, "NETSYNC103 flags Net-Sync repo Runtime/Core");
        }

        private static List<Diagnostic> GetDeterminismDiagnostics(Document document)
        {
            var compilation = document.Project.GetCompilationAsync().Result;
            if (compilation == null) return new List<Diagnostic>();
            var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new DeterminismAnalyzer()));
            var result = withAnalyzers.GetAnalyzerDiagnosticsAsync().Result;
            return result.Where(d => d.Id.StartsWith("NSD", StringComparison.Ordinal)).ToList();
        }

        private static string ApplyFix(Document document, Diagnostic diagnostic)
        {
            var provider = new MathToFixedCodeFixProvider();
            var actions = new List<CodeAction>();
            var fixContext = new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None);
            provider.RegisterCodeFixesAsync(fixContext).Wait();
            if (actions.Count == 0) return string.Empty;
            var ops = actions[0].GetOperationsAsync(CancellationToken.None).Result;
            var apply = ops.OfType<ApplyChangesOperation>().FirstOrDefault();
            if (apply == null) return string.Empty;
            var newDoc = apply.ChangedSolution.GetDocument(document.Id);
            if (newDoc == null) return string.Empty;
            return newDoc.GetTextAsync().Result.ToString();
        }

        private static List<Diagnostic> GetCompileErrors(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "Fixed.cs");
            var compilation = CSharpCompilation.Create(
                "FixCompile",
                new[] { tree },
                BuildReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            return compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        }

        private static void TestCodeFix_Nsd002MathToFixedMath()
        {
            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject("FixTest", LanguageNames.CSharp)
                .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .AddMetadataReferences(BuildReferences());
            const string source = @"
using System;
using NetSync.Determinism;
[assembly: Deterministic]
public class C
{
    public Fix64 M() { return FixedMath.Abs((int)Math.Sqrt(4)) == 0 ? FixedMath.One : FixedMath.Zero; }
    public void Mpi() { var p = Math.PI; }
    public void Mvar() { var r = Math.Sqrt(4); }
}";
            var document = project.AddDocument("Fix.cs", SourceText.From(source), filePath: "Fix.cs");
            var diags = GetDeterminismDiagnostics(document);

            var sqrtDiag = diags.FirstOrDefault(d => d.Id == "NSD002" && d.GetMessage().Contains("System.Math.Sqrt"));
            Check(sqrtDiag != null, "NSD002 reports Math.Sqrt for code fix test");
            if (sqrtDiag != null)
            {
                var fixedText = ApplyFix(document, sqrtDiag);
                Check(fixedText.Contains("global::NetSync.Determinism.FixedMath.Sqrt("), "NSD002 code fix rewrites Math.Sqrt to FixedMath.Sqrt");
                Check(GetCompileErrors(fixedText).Count == 0, "NSD002 code fix Math.Sqrt result compiles");
            }

            var piDiag = diags.FirstOrDefault(d => d.Id == "NSD002" && d.GetMessage().Contains("System.Math.PI"));
            Check(piDiag != null, "NSD002 reports Math.PI property");
            if (piDiag != null)
            {
                var fixedText = ApplyFix(document, piDiag);
                Check(fixedText.Contains("global::NetSync.Determinism.FixedMath.Pi"), "NSD002 code fix rewrites Math.PI to FixedMath.Pi");
                Check(GetCompileErrors(fixedText).Count == 0, "NSD002 code fix Math.PI result compiles");
            }

            // 不兼容上下文/实参类型：不应提供修复（避免生成编译不过的代码）
            const string incompatibleSource = @"
using System;
using NetSync.Determinism;
[assembly: Deterministic]
public class E
{
    public double D() { return Math.Sqrt(4); }
    public int I() { return Math.Abs(-5); }
    public float F(float x) { return MathF.Abs(x); }
    public double Dp() { return Math.PI; }
}";
            var docIncompatible = project.AddDocument("Incompatible.cs", SourceText.From(incompatibleSource), filePath: "Incompatible.cs");
            var diagsInc = GetDeterminismDiagnostics(docIncompatible);
            foreach (var needle in new[] { "System.Math.Sqrt", "System.Math.Abs", "System.MathF.Abs", "System.Math.PI" })
            {
                var d = diagsInc.FirstOrDefault(x => x.Id == "NSD002" && x.GetMessage().Contains(needle));
                Check(d != null, "NSD002 still reports " + needle + " in incompatible context");
                if (d != null) Check(ApplyFix(docIncompatible, d).Length == 0, "NSD002 code fix skipped incompatible " + needle);
            }

            const string noFixSource = @"
using System;
using NetSync.Determinism;
[assembly: Deterministic]
public class D
{
    public void M() { var g = Guid.NewGuid(); }
}";
            var doc2 = project.AddDocument("Fix2.cs", SourceText.From(noFixSource), filePath: "Fix2.cs");
            var diags2 = GetDeterminismDiagnostics(doc2);
            var guidDiag = diags2.FirstOrDefault(d => d.Id == "NSD002" && d.GetMessage().Contains("Guid"));
            Check(guidDiag != null, "NSD002 still reports Guid.NewGuid");
            if (guidDiag != null)
            {
                var fixedText = ApplyFix(doc2, guidDiag);
                Check(fixedText.Length == 0, "NSD002 code fix offers nothing for Guid.NewGuid");
            }
        }

        public static void RunAll()
        {
            TestUsageAnalyzer_SyncVarEntityRefs();
            TestUsageAnalyzer_CoreForbidUnityEngine();
            TestCodeFix_Nsd002MathToFixedMath();
        }
    }
}
