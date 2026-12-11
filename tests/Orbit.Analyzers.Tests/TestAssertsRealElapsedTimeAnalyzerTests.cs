using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Orbit.Analyzers.Tests;

public sealed class TestAssertsRealElapsedTimeAnalyzerTests
{
    private const string TestAssembly = "Orbit.Infrastructure.Tests";

    private const string AssertionStubs = """
        namespace Xunit
        {
            public static class Assert { public static void True(bool condition) { } }
            [System.AttributeUsage(System.AttributeTargets.All, AllowMultiple = true)]
            public sealed class TraitAttribute(string name, string value) : System.Attribute { }
        }
        public static class AssertionExtensions { public static Assertion<T> Should<T>(this T subject) => new(); }
        public sealed class Assertion<T>
        {
            public Assertion<T> And => this;
            public Assertion<T> BeLessThan(T limit) => this;
            public Assertion<T> BeLessThanOrEqualTo(T limit) => this;
            public Assertion<T> BeGreaterThan(T limit) => this;
            public Assertion<T> BeGreaterThanOrEqualTo(T limit) => this;
        }
        """;

    [Fact]
    public Task Flags_An_Upper_Bound_On_A_Stopwatch_Or_A_Real_Clock_Difference() => VerifyAnalyzerAsync("""
        using System;
        using System.Diagnostics;
        using Xunit;

        public sealed class ClockTests
        {
            public void Bounds()
            {
                var timer = Stopwatch.StartNew();
                {|ORBIT0007:timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8))|};
                var milliseconds = timer.ElapsedMilliseconds;
                {|ORBIT0007:milliseconds.Should().BeLessThanOrEqualTo(10_000)|};
                {|ORBIT0007:timer.Elapsed.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThan(TimeSpan.FromSeconds(8))|};
                var stamp = Stopwatch.GetTimestamp();
                {|ORBIT0007:Stopwatch.GetElapsedTime(stamp).Should().BeLessThan(TimeSpan.FromSeconds(1))|};
                var start = DateTime.UtcNow;
                var end = DateTime.UtcNow;
                {|ORBIT0007:(end - start).Should().BeLessThan(TimeSpan.FromSeconds(5))|};
                var provider = TimeProvider.System.GetTimestamp();
                {|ORBIT0007:TimeProvider.System.GetElapsedTime(provider).Should().BeLessThan(TimeSpan.FromSeconds(5))|};
                {|ORBIT0007:Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8))|};
                {|ORBIT0007:Assert.True(TimeSpan.FromSeconds(8) > timer.Elapsed)|};
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_A_Lower_Bound_A_Fake_Clock_And_An_Unrelated_Upper_Bound() => VerifyAnalyzerAsync("""
        using System;
        using System.Diagnostics;
        using Xunit;

        public sealed class FakeClock
        {
            public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;
            public void Advance(TimeSpan by) => UtcNow += by;
        }

        public sealed class ClockTests
        {
            public void Bounds()
            {
                var timer = Stopwatch.StartNew();
                timer.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
                Assert.True(timer.Elapsed >= TimeSpan.FromSeconds(2));
                Assert.True(TimeSpan.FromSeconds(2) <= timer.Elapsed);
                var clock = new FakeClock();
                var start = clock.UtcNow;
                clock.Advance(TimeSpan.FromSeconds(2));
                (clock.UtcNow - start).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(2));
                Assert.True(clock.UtcNow - start < TimeSpan.FromSeconds(3));
                var calls = 3;
                calls.Should().BeLessThan(4);
            }
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_A_Method_Or_A_Class_Marked_As_A_Performance_Measurement() => VerifyAnalyzerAsync("""
        using System;
        using System.Diagnostics;
        using Xunit;

        public sealed class ClockTests
        {
            [Trait("Category", "Performance")]
            public void Measured() => Stopwatch.StartNew().Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));

            [Trait("Category", "Slow")]
            public void OtherTrait() => {|ORBIT0007:Stopwatch.StartNew().Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8))|};
        }

        [Trait("Category", "Performance")]
        public sealed class RankingPerformanceTests
        {
            public void Measured() => Stopwatch.StartNew().Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        }
        """, TestAssembly);

    [Fact]
    public Task Ignores_An_Assembly_That_Is_Not_A_Test_Project() => VerifyAnalyzerAsync("""
        using System;
        using System.Diagnostics;

        public sealed class StartupCheck
        {
            public void Elapsed() => Stopwatch.StartNew().Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        }
        """, "Orbit.Api");

    private static Task VerifyAnalyzerAsync(string source, string assemblyName)
    {
        var test = new CSharpAnalyzerTest<TestAssertsRealElapsedTimeAnalyzer, DefaultVerifier>
        {
            TestCode = source,
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80,
        };
        test.TestState.Sources.Add(AssertionStubs);
        test.SolutionTransforms.Add((solution, projectId) => solution.WithProjectAssemblyName(projectId, assemblyName));
        return test.RunAsync();
    }
}
