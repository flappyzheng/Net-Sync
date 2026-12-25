#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NetSync.Determinism;
using NetSync.Determinism.Analyzer;

namespace NetSyncVerify
{
    public static class DeterminismTests
    {
        private static void Check(bool condition, string name) => Program.Check(condition, name);

        private static void CheckNear(Fix64 actual, Fix64 expected, long toleranceRaw, string name)
        {
            var diff = actual.Raw - expected.Raw;
            if (diff < 0) diff = -diff;
            Check(diff <= toleranceRaw, name);
        }

        private static void TestFix64_ParseFormat()
        {
            Check(Fix64.Parse("1").Raw == Fix64.OneRaw, "Fix64 parse 1");
            Check(Fix64.Parse("1.5").Raw == 6442450944L, "Fix64 parse 1.5 exact");
            Check(Fix64.Parse("-0.5").Raw == -(1L << 31), "Fix64 parse -0.5 exact");
            Check(Fix64.Parse("0.00000000023283064365386962890625").Raw == 1L, "Fix64 parse smallest precision step");
            Check(Fix64.Parse("  +2.25 ").Raw == 9663676416L, "Fix64 parse +2.25 trimmed");
            Check(Fix64.Parse("1") == Fix64.One, "Fix64 parse/operator eq");

            var threw = false;
            try { Fix64.Parse("abc"); } catch (FormatException) { threw = true; }
            Check(threw, "Fix64 parse invalid format throws");
            threw = false;
            try { Fix64.Parse(""); } catch (FormatException) { threw = true; }
            Check(threw, "Fix64 parse empty throws");
            threw = false;
            try { Fix64.Parse("3000000000"); } catch (OverflowException) { threw = true; }
            Check(threw, "Fix64 parse out of range throws");

            Check(Fix64.Parse("1.245").ToFixed2String() == "1.24", "toFixed2 1.245 parse truncates slightly below half (Q32.32)");
            Check(Fix64.Parse("-1.245").ToFixed2String() == "-1.24", "toFixed2 negative truncation consistent");
            Check(Fix64.Parse("2.344").ToFixed2String() == "2.34", "toFixed2 truncates below half");
            Check(Fix64.Parse("1.006").ToFixed2String() == "1.01", "toFixed2 rounds up above half");
            Check(Fix64.Parse("1.004").ToFixed2String() == "1.00", "toFixed2 rounds down below half");
            Check(Fix64.Parse("1.999").ToFixed2String() == "2.00", "toFixed2 carry into integer");
            Check(Fix64.Parse("-1.999").ToFixed2String() == "-2.00", "toFixed2 negative carry");
            Check(new Fix64(Fix64.OneRaw + Fix64.HalfRaw).ToFixed2String() == "1.50", "toFixed2 exact binary half value");
            Check(Fix64.Parse("3").ToFixed2String() == "3.00", "toFixed2 pads 2 digits");
            Check(Fix64.Parse("-0.001").ToFixed2String() == "-0.00", "toFixed2 negative near zero keeps sign");
            Check(Fix64.Parse("1.5").ToString() == "1.5", "Fix64 ToString trims zeros");
            Check(Fix64.FromInt(7).Raw == (7L << 32), "Fix64 FromInt");
            Check(Fix64.FromLong(-3).Raw == (-3L << 32), "Fix64 FromLong");
        }

        private static void TestFix64_Arithmetic()
        {
            var a = Fix64.Parse("2.5");
            var b = Fix64.Parse("1.25");
            Check((a + b) == Fix64.Parse("3.75"), "Fix64 add");
            Check((a - b) == Fix64.Parse("1.25"), "Fix64 sub");
            Check((-a) == Fix64.Parse("-2.5"), "Fix64 negate");
            Check((a * b) == Fix64.Parse("3.125"), "Fix64 mul exact");
            Check((Fix64.Parse("10") / Fix64.Parse("4")) == Fix64.Parse("2.5"), "Fix64 div exact");
            Check((a * b) == (b * a), "Fix64 mul commutative");

            // 结果向零截断：1/3 raw = floor(2^32 / 3)
            Check((Fix64.One / Fix64.Parse("3")).Raw == (1L << 32) / 3, "Fix64 div truncates toward zero");
            // 负数乘法向零截断：-1/3*3? 使用 -2.5 * 0.333333333 检查符号与截断一致
            var negMul = Fix64.Parse("-1.5") * Fix64.Parse("1");
            Check(negMul == Fix64.Parse("-1.5"), "Fix64 negative mul exact");
            var tinyNeg = new Fix64(-1) * Fix64.One;
            Check(tinyNeg.Raw == -1, "Fix64 tiny negative truncates toward zero");

            // Floor / Round / ToInt
            Check(Fix64.Parse("-0.1").Floor() == Fix64.FromInt(-1), "Fix64 Floor negative goes to -inf");
            Check(Fix64.Parse("1.9").Floor() == Fix64.One, "Fix64 Floor positive");
            Check(Fix64.Parse("-1.0").Floor() == Fix64.FromInt(-1), "Fix64 Floor exact negative");
            Check(Fix64.Parse("1.5").Round() == Fix64.FromInt(2), "Fix64 Round half up");
            Check(Fix64.Parse("-1.5").Round() == Fix64.FromInt(-2), "Fix64 Round half away from zero negative");
            Check(Fix64.Parse("1.49").Round() == Fix64.One, "Fix64 Round below half");
            Check(Fix64.Parse("-1.49").Round() == Fix64.FromInt(-1), "Fix64 Round negative below half");
            Check(Fix64.Parse("-2.9").ToInt() == -2, "Fix64 ToInt truncates toward zero");
            Check(Fix64.Parse("2.9").ToInt() == 2, "Fix64 ToInt positive");

            // 边界 / 异常
            var threw = false;
            try { var _ = Fix64.FromRaw(long.MaxValue) + Fix64.One; } catch (OverflowException) { threw = true; }
            Check(threw, "Fix64 add overflow throws");
            threw = false;
            try { var _ = Fix64.One / Fix64.Zero; } catch (DivideByZeroException) { threw = true; }
            Check(threw, "Fix64 divide by zero throws");
            threw = false;
            try { var _ = Fix64.Parse("100000") * Fix64.Parse("100000"); } catch (OverflowException) { threw = true; }
            Check(threw, "Fix64 mul overflow throws");

            Check(Fix64.Abs(Fix64.Parse("-3.5")) == Fix64.Parse("3.5"), "Fix64 Abs");
            Check(FixedMath.Min(Fix64.FromInt(1), Fix64.FromInt(2)) == Fix64.FromInt(1), "FixedMath Min");
            Check(FixedMath.Max(Fix64.FromInt(1), Fix64.FromInt(2)) == Fix64.FromInt(2), "FixedMath Max");
        }

        private static void TestFixedMath_Sqrt()
        {
            Check(FixedMath.Sqrt(Fix64.Parse("4")) == Fix64.FromInt(2), "Sqrt(4) == 2");
            Check(FixedMath.Sqrt(Fix64.Zero) == Fix64.Zero, "Sqrt(0) == 0");
            Check(FixedMath.Sqrt(Fix64.One) == Fix64.One, "Sqrt(1) == 1");
            Check(FixedMath.Sqrt(Fix64.Parse("2.25")) == Fix64.Parse("1.5"), "Sqrt(2.25) == 1.5");
            CheckNear(FixedMath.Sqrt(Fix64.FromInt(2)), Fix64.Parse("1.414213562"), 16, "Sqrt(2) approx");
            var threw = false;
            try { FixedMath.Sqrt(Fix64.FromInt(-1)); } catch (ArgumentOutOfRangeException) { threw = true; }
            Check(threw, "Sqrt negative throws");
        }

        private static void TestFixedMath_Trig()
        {
            CheckNear(FixedMath.Sin(Fix64.Zero), Fix64.Zero, 8, "Sin(0) == 0");
            CheckNear(FixedMath.Cos(Fix64.Zero), Fix64.One, 8, "Cos(0) == 1");
            CheckNear(FixedMath.Sin(FixedMath.HalfPi), Fix64.One, 32, "Sin(pi/2) == 1");
            CheckNear(FixedMath.Cos(FixedMath.HalfPi), Fix64.Zero, 32, "Cos(pi/2) == 0");
            CheckNear(FixedMath.Sin(FixedMath.Pi), Fix64.Zero, 64, "Sin(pi) == 0");
            CheckNear(FixedMath.Cos(FixedMath.Pi), Fix64.NegativeOne, 32, "Cos(pi) == -1");
            CheckNear(FixedMath.Sin(Fix64.Parse("0.5")), Fix64.Parse("0.479425539"), 32, "Sin(0.5) approx");
            CheckNear(FixedMath.Cos(Fix64.Parse("0.5")), Fix64.Parse("0.877582562"), 32, "Cos(0.5) approx");
            CheckNear(FixedMath.Sin(Fix64.Parse("-0.5")), Fix64.Parse("-0.479425539"), 32, "Sin(-0.5) approx");
            // 大角度归约
            CheckNear(FixedMath.Sin(FixedMath.TwoPi + FixedMath.HalfPi), Fix64.One, 64, "Sin(2pi + pi/2) == 1");

            CheckNear(FixedMath.Atan2(Fix64.One, Fix64.One), Fix64.Parse("0.785398163"), 32, "Atan2(1,1) == pi/4");
            CheckNear(FixedMath.Atan2(Fix64.Zero, Fix64.One), Fix64.Zero, 8, "Atan2(0,1) == 0");
            CheckNear(FixedMath.Atan2(Fix64.One, Fix64.Zero), FixedMath.HalfPi, 8, "Atan2(1,0) == pi/2");
            CheckNear(FixedMath.Atan2(Fix64.One, Fix64.NegativeOne), Fix64.Parse("2.35619449"), 32, "Atan2(1,-1) == 3pi/4");
            CheckNear(FixedMath.Atan2(Fix64.NegativeOne, Fix64.NegativeOne), Fix64.Parse("-2.35619449"), 32, "Atan2(-1,-1) == -3pi/4");
            CheckNear(FixedMath.Acos(Fix64.Zero), FixedMath.HalfPi, 32, "Acos(0) == pi/2");
            CheckNear(FixedMath.Acos(Fix64.One), Fix64.Zero, 32, "Acos(1) == 0");
            CheckNear(FixedMath.Acos(Fix64.NegativeOne), FixedMath.Pi, 32, "Acos(-1) == pi");
            CheckNear(FixedMath.Acos(Fix64.Parse("0.5")), Fix64.Parse("1.047197551"), 64, "Acos(0.5) == pi/3");
        }

        private static void TestDeterministicRandom()
        {
            var rng = new DeterministicRandom(123456789UL);
            const ulong s0 = 2466975172287755897UL;
            const ulong s1 = 8832083440362974766UL;
            Check(GetPrivateState(rng, out var a0, out var a1) && a0 == s0 && a1 == s1, "DeterministicRandom SplitMix64 seed vector");

            var r2 = new DeterministicRandom(123456789UL);
            Check(r2.NextULong() == 12593569025416416538UL, "xorshift128+ vector #1");
            Check(r2.NextULong() == 17794250748714895737UL, "xorshift128+ vector #2");
            Check(r2.NextULong() == 3396150792924753897UL, "xorshift128+ vector #3");
            Check(r2.NextULong() == 15194631381006128383UL, "xorshift128+ vector #4");

            var r3 = new DeterministicRandom(123456789UL);
            Check(r3.NextUInt() == 2932168782u, "NextUInt vector #1");
            Check(r3.NextUInt() == 4143046855u, "NextUInt vector #2");
            Check(r3.NextUInt() == 790727975u, "NextUInt vector #3");

            var r4 = new DeterministicRandom(777UL);
            for (var i = 0; i < 1000; i++)
            {
                var u = r4.NextUnitFix64();
                if (u.Raw < 0 || u.Raw >= Fix64.OneRaw)
                {
                    Check(false, "NextUnitFix64 in [0,1)");
                    break;
                }
            }

            Check(true, "NextUnitFix64 range checked over 1000 draws");

            var r5 = new DeterministicRandom(42UL);
            for (var i = 0; i < 200; i++)
            {
                var v = r5.NextInt(7);
                if (v < 0 || v >= 7)
                {
                    Check(false, "NextInt in [0,7)");
                    break;
                }
            }

            Check(true, "NextInt range checked over 200 draws");

            // 两实例同种子序列一致
            var ra = new DeterministicRandom(999UL);
            var rb = new DeterministicRandom(999UL);
            var same = true;
            for (var i = 0; i < 50; i++) same &= ra.NextULong() == rb.NextULong();
            Check(same, "DeterministicRandom same seed same sequence");

            // SplitMix64 固定向量
            var st = 0UL;
            var first = DeterministicRandom.SplitMix64(ref st);
            Check(first == 0xE220A8397B1DCDAFUL, "SplitMix64(0) first vector");
        }

        private static bool GetPrivateState(DeterministicRandom rng, out ulong s0, out ulong s1)
        {
            var f0 = typeof(DeterministicRandom).GetField("_s0", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var f1 = typeof(DeterministicRandom).GetField("_s1", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (f0 == null || f1 == null)
            {
                s0 = 0;
                s1 = 0;
                return false;
            }

            s0 = (ulong)f0.GetValue(rng)!;
            s1 = (ulong)f1.GetValue(rng)!;
            return true;
        }

        // ---------------- Analyzer (NSD001~NSD007) ----------------

        private static List<Diagnostic> RunAnalyzer(string source, bool deterministicAssembly = true)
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

            var netSyncLocation = typeof(Fix64).Assembly.Location;
            if (!string.IsNullOrEmpty(netSyncLocation))
            {
                references.Add(MetadataReference.CreateFromFile(netSyncLocation));
            }

            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var trees = new List<SyntaxTree>();
            if (deterministicAssembly)
            {
                trees.Add(CSharpSyntaxTree.ParseText("[assembly: NetSync.Determinism.Deterministic]", parseOptions));
            }

            trees.Add(CSharpSyntaxTree.ParseText(source, parseOptions));
            var compilation = CSharpCompilation.Create(
                "DetTest",
                trees,
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
            {
                Console.WriteLine("DetTest compile errors: " + string.Join(" | ", errors.Select(d => d.ToString())));
            }

            var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new DeterminismAnalyzer()));
            var result = withAnalyzers.GetAnalyzerDiagnosticsAsync().Result;
            return result.Where(d => d.Id.StartsWith("NSD", StringComparison.Ordinal)).ToList();
        }

        private static int CountId(List<Diagnostic> diagnostics, string id) => diagnostics.Count(d => d.Id == id);

        private static void TestAnalyzer_Nsd001()
        {
            var diags = RunAnalyzer(@"
using System.Collections.Generic;
public class C
{
    float a;
    double b;
    decimal c;
    List<float> d;
    public double M(float p) { var q = 1.5f; return p; }
}");
            Check(CountId(diags, "NSD001") >= 4, "NSD001 flags float/double/decimal/generic/local");

            var clean = RunAnalyzer(@"
public class C { long a; int b; string s; }");
            Check(CountId(clean, "NSD001") == 0, "NSD001 clean for integers");

            var inactive = RunAnalyzer("public class C { float a; }", deterministicAssembly: false);
            Check(CountId(inactive, "NSD001") == 0, "NSD001 inactive without assembly attribute");
        }

        private static void TestAnalyzer_Nsd002()
        {
            var diags = RunAnalyzer(@"
using System;
using System.Diagnostics;
public class C
{
    public void M()
    {
        var x = Math.Sqrt(4);
        var y = Math.Abs(1);
        var now = DateTime.Now;
        var utc = DateTime.UtcNow;
        var today = DateTime.Today;
        var dto = DateTimeOffset.UtcNow;
        var r = new Random();
        var r2 = Random.Shared;
        var g = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var t = Environment.TickCount;
        var t2 = Environment.TickCount64;
        System.Threading.Thread.Sleep(1);
    }
}");
            Check(CountId(diags, "NSD002") >= 12, "NSD002 flags non-deterministic APIs");
            Check(CountId(diags, "NSD001") == 0, "NSD002 doesn't emit NSD001 by accident");

            var clean = RunAnalyzer(@"
using NetSync.Determinism;
public class C
{
    public int M() { return Fix64.Parse(""1.5"") > Fix64.One ? 1 : 0; }
}");
            Check(CountId(clean, "NSD002") == 0, "NSD002 clean with Fix64");
        }

        private static void TestAnalyzer_Nsd003()
        {
            var diags = RunAnalyzer(@"
using System.Globalization;
public class C
{
    public void M()
    {
        var a = int.Parse(""1"");
        var b = (5).ToString();
        var c = string.Format(""{0}"", 1);
    }

    public void Good()
    {
        var a = int.Parse(""1"", CultureInfo.InvariantCulture);
        var b = (5).ToString(CultureInfo.InvariantCulture);
        var c = string.Format(CultureInfo.InvariantCulture, ""{0}"", 1);
    }
}");
            Check(CountId(diags, "NSD003") == 3, "NSD003 flags numeric Parse/ToString/string.Format without InvariantCulture");
        }

        private static void TestAnalyzer_Nsd004()
        {
            var diags = RunAnalyzer(@"
using System.Collections.Generic;
public class C
{
    public void M()
    {
        var dict = new Dictionary<int, int>();
        foreach (var kv in dict) { }
        var keys = dict.Keys;
        var set = new HashSet<int>();
        foreach (var v in set) { }
    }

    public void Allowed()
    {
        var dict = new Dictionary<int, int>();
        // deterministic-allow: sorted before use
        foreach (var kv in dict) { }
    }
}");
            Check(CountId(diags, "NSD004") == 3, "NSD004 warns Dictionary/HashSet foreach/Keys/Values");
            Check(diags.Where(d => d.Id == "NSD004").All(d => d.Severity == DiagnosticSeverity.Warning), "NSD004 severity is Warning");
        }

        private static void TestAnalyzer_Nsd005()
        {
            var diags = RunAnalyzer(@"
public class C
{
    public int M(string s) { return s.GetHashCode(); }
    public int Clean(int x) { return x.GetHashCode(); }
}");
            Check(CountId(diags, "NSD005") == 1, "NSD005 flags string.GetHashCode only");
        }

        private static void TestAnalyzer_Nsd006()
        {
            var diags = RunAnalyzer(@"
using System;
using System.Runtime.InteropServices;
public unsafe class C
{
    [DllImport(""foo"")]
    public static extern void Bar();
    public void M()
    {
        Marshal.FreeHGlobal(IntPtr.Zero);
        int* p = null;
    }

    public unsafe void U() { fixed (int* p = new int[1]) { } }
}");
            Check(CountId(diags, "NSD006") >= 4, "NSD006 flags unsafe/DllImport/Marshal");
        }

        private static void TestAnalyzer_Nsd007()
        {
            var diags = RunAnalyzer(@"
using System;
using NetSync.Determinism;
[DeterministicData]
public class BadDto
{
    public float X;
    public double Y;
    public Random R;
    public Fix64 Good;
}

[DeterministicData]
public class GoodDto
{
    public long X;
    public Fix64 Y;
    public int[] Values;
}");
            Check(CountId(diags, "NSD007") == 3, "NSD007 flags forbidden types in DeterministicData");
            Check(diags.Where(d => d.Id == "NSD007").All(d => d.Severity == DiagnosticSeverity.Error), "NSD007 severity Error");
        }

        private static void TestFixedMath_Extra()
        {
            CheckNear(FixedMath.Atan(Fix64.One), Fix64.Parse("0.785398163"), 32, "Atan(1) == pi/4");
            CheckNear(FixedMath.Atan(Fix64.Zero), Fix64.Zero, 8, "Atan(0) == 0");
            CheckNear(FixedMath.Asin(Fix64.One), FixedMath.HalfPi, 32, "Asin(1) == pi/2");
            CheckNear(FixedMath.Asin(Fix64.Parse("0.5")), Fix64.Parse("0.523598776"), 64, "Asin(0.5) == pi/6");
            CheckNear(FixedMath.Tan(FixedMath.Pi / Fix64.FromInt(4)), Fix64.One, 128, "Tan(pi/4) == 1");
            Check(FixedMath.Lerp(Fix64.FromInt(2), Fix64.FromInt(4), Fix64.Parse("0.5")) == Fix64.FromInt(3), "Lerp(2,4,0.5)==3");
            Check(FixedMath.Clamp(Fix64.FromInt(5), Fix64.Zero, Fix64.FromInt(3)) == Fix64.FromInt(3), "Clamp high");
            Check(FixedMath.Clamp(Fix64.FromInt(-1), Fix64.Zero, Fix64.FromInt(3)) == Fix64.Zero, "Clamp low");
            Check(FixedMath.Clamp01(Fix64.Parse("1.5")) == Fix64.One, "Clamp01 high");
            Check(FixedMath.Repeat(Fix64.Parse("-0.25"), Fix64.One) == Fix64.Parse("0.75"), "Repeat negative wraps into [0,length)");
            Check(FixedMath.Repeat(Fix64.FromInt(5), Fix64.FromInt(2)) == Fix64.One, "Repeat(5,2)==1");
            CheckNear(FixedMath.DeltaAngle(Fix64.Parse("3.0"), Fix64.Parse("0.1")), Fix64.Parse("-2.9"), 128, "DeltaAngle wraps backward across pi");
            CheckNear(FixedMath.DeltaAngle(Fix64.Parse("0.1"), Fix64.Parse("3.0")), Fix64.Parse("2.9"), 128, "DeltaAngle forward within pi");
            CheckNear(FixedMath.DeltaAngle(Fix64.Parse("3.0"), Fix64.Parse("3.3")), Fix64.Parse("0.3"), 128, "DeltaAngle small positive");
        }

        private static void TestFixVector2()
        {
            var a = new FixVector2(1, 2);
            var b = new FixVector2(3, 4);
            Check(a + b == new FixVector2(4, 6), "FixVector2 add");
            Check(b - a == new FixVector2(2, 2), "FixVector2 sub");
            Check(new FixVector2(3, 4).Magnitude == Fix64.FromInt(5), "FixVector2 magnitude 3-4-5");
            Check(FixVector2.Dot(a, b) == Fix64.FromInt(11), "FixVector2 Dot");
            Check(FixVector2.Distance(FixVector2.Zero, new FixVector2(3, 4)) == Fix64.FromInt(5), "FixVector2 Distance");
            var n = new FixVector2(3, 4).Normalized;
            CheckNear(n.X, Fix64.Parse("0.6"), 16, "FixVector2 normalized x");
            CheckNear(n.Y, Fix64.Parse("0.8"), 16, "FixVector2 normalized y");
            Check(FixVector2.Zero.Normalized == FixVector2.Zero, "FixVector2 zero normalized is zero");
            Check(FixVector2.Lerp(FixVector2.Zero, new FixVector2(4, 8), Fix64.Parse("0.25")) == new FixVector2(1, 2), "FixVector2 Lerp");
            Check(a * Fix64.FromInt(3) == new FixVector2(3, 6), "FixVector2 scale right");
            Check(Fix64.FromInt(3) * a == new FixVector2(3, 6), "FixVector2 scale left");
            Check(-a == new FixVector2(-1, -2), "FixVector2 negate");
            Check(new FixVector2(10, 0).SqrMagnitude == Fix64.FromInt(100), "FixVector2 SqrMagnitude");
        }

        private static void TestFixVector3()
        {
            var r = new FixVector3(1, 0, 0);
            var u = new FixVector3(0, 1, 0);
            var f = new FixVector3(0, 0, 1);
            Check(FixVector3.Cross(r, u) == f, "FixVector3 Cross(right,up)==forward");
            Check(FixVector3.Cross(u, r) == -f, "FixVector3 Cross(up,right)==-forward");
            Check(FixVector3.Dot(r, u) == Fix64.Zero, "FixVector3 Dot orthogonal");
            Check(FixVector3.Distance(FixVector3.Zero, new FixVector3(2, 3, 6)) == Fix64.FromInt(7), "FixVector3 Distance 2-3-6-7");
            Check(new FixVector3(0, 0, 2).Normalized == f, "FixVector3 Normalized z");
            Check(FixVector3.Zero.Normalized == FixVector3.Zero, "FixVector3 zero normalized is zero");
            Check(FixVector3.Lerp(FixVector3.Zero, new FixVector3(2, 4, 6), Fix64.Parse("0.5")) == new FixVector3(1, 2, 3), "FixVector3 Lerp");
            Check(r + u == new FixVector3(1, 1, 0), "FixVector3 add");
            Check(r * Fix64.FromInt(2) == new FixVector3(2, 0, 0), "FixVector3 scale");
        }

        private static void TestFixQuaternionAndMatrix()
        {
            var q = FixQuaternion.FromAxisAngle(FixVector3.Forward, FixedMath.HalfPi); // 绕 Z 轴 +90°
            var rotated = FixQuaternion.Rotate(q, FixVector3.Right);
            CheckNear(rotated.X, Fix64.Zero, 64, "quat rotate right by 90z -> x ~ 0");
            CheckNear(rotated.Y, Fix64.One, 64, "quat rotate right by 90z -> y ~ 1");
            CheckNear(rotated.Z, Fix64.Zero, 64, "quat rotate right by 90z -> z ~ 0");

            var euler = FixQuaternion.FromEuler(Fix64.Zero, Fix64.Zero, FixedMath.HalfPi);
            var rotatedEuler = euler.Rotate(FixVector3.Right);
            CheckNear(rotatedEuler.Y, Fix64.One, 128, "quat FromEuler z=90 rotates right to up");

            var back = q * FixQuaternion.Inverse(q);
            CheckNear(back.X, Fix64.Zero, 64, "q * inverse.x ~ 0");
            CheckNear(back.Y, Fix64.Zero, 64, "q * inverse.y ~ 0");
            CheckNear(back.Z, Fix64.Zero, 64, "q * inverse.z ~ 0");
            CheckNear(back.W, Fix64.One, 64, "q * inverse.w ~ 1");

            var m = FixMatrix3x3.CreateFromQuaternion(q);
            var mv = m.Transform(FixVector3.Right);
            CheckNear(mv.X, Fix64.Zero, 64, "matrix from quat -> x ~ 0");
            CheckNear(mv.Y, Fix64.One, 64, "matrix from quat -> y ~ 1");
            Check(FixMatrix3x3.Identity.Transform(FixVector3.Right) == FixVector3.Right, "identity matrix transform");
            Check(FixMatrix3x3.Determinant(FixMatrix3x3.Identity) == Fix64.One, "identity determinant 1");
            var mmt = m * FixMatrix3x3.Transpose(m);
            var ortho = mmt.Transform(new FixVector3(2, 3, 5));
            CheckNear(ortho.X, Fix64.FromInt(2), 128, "rotation matrix orthonormal M*M^T x");
            CheckNear(ortho.Y, Fix64.FromInt(3), 128, "rotation matrix orthonormal M*M^T y");
            CheckNear(ortho.Z, Fix64.FromInt(5), 128, "rotation matrix orthonormal M*M^T z");
            var prod = m * FixMatrix3x3.CreateFromQuaternion(FixQuaternion.FromAxisAngle(FixVector3.Forward, -FixedMath.HalfPi));
            var pv = prod.Transform(FixVector3.Right);
            CheckNear(pv.X, Fix64.One, 128, "M(90z) * M(-90z) restores right.x");
            CheckNear(pv.Y, Fix64.Zero, 128, "M(90z) * M(-90z) restores right.y");
        }

        private static void TestDeterministicRandomState()
        {
            var rng = new DeterministicRandom(123456789UL);
            rng.NextULong();
            rng.NextULong();
            rng.GetState(out var s0, out var s1);
            Check(s0 == rng.State0 && s1 == rng.State1, "DeterministicRandom GetState matches State0/State1");

            var restored = new DeterministicRandom(s0, s1);
            var cloned = rng.Clone();
            var same = true;
            for (var i = 0; i < 8; i++)
            {
                var a = rng.NextULong();
                same &= a == restored.NextULong() && a == cloned.NextULong();
            }
            Check(same, "DeterministicRandom restored state continues identical sequence");

            // 前进后再 SetState 回到保存点，序列可重放
            rng.GetState(out var saved0, out var saved1);
            var expected = rng.NextULong();
            rng.NextULong();
            rng.NextULong();
            rng.SetState(saved0, saved1);
            Check(rng.NextULong() == expected, "DeterministicRandom SetState rewinds to saved point");

            var zeroState = new DeterministicRandom(0UL, 0UL);
            Check(zeroState.State0 != 0UL || zeroState.State1 != 0UL, "DeterministicRandom zero state falls back to non-zero constants");
        }

        public static void RunAll()
        {
            TestFix64_ParseFormat();
            TestFix64_Arithmetic();
            TestFixedMath_Sqrt();
            TestFixedMath_Trig();
            TestFixedMath_Extra();
            TestFixVector2();
            TestFixVector3();
            TestFixQuaternionAndMatrix();
            TestDeterministicRandom();
            TestDeterministicRandomState();
            TestAnalyzer_Nsd001();
            TestAnalyzer_Nsd002();
            TestAnalyzer_Nsd003();
            TestAnalyzer_Nsd004();
            TestAnalyzer_Nsd005();
            TestAnalyzer_Nsd006();
            TestAnalyzer_Nsd007();
        }
    }
}
