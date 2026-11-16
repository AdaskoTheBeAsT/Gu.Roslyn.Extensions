namespace Gu.Roslyn.AnalyzerExtensions.Tests.Cache;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

public static class SyntaxTreeCacheTests
{
    [Test]
    public static void SemanticModelForUsesCompilationAsPartOfCacheKey()
    {
        var shared = CSharpSyntaxTree.ParseText("class C { object M() => X.Value; }");
        var definitionA = CSharpSyntaxTree.ParseText("static class X { public static int Value => 1; }");
        var definitionB = CSharpSyntaxTree.ParseText("static class X { public static string Value => string.Empty; }");
        var references = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilationA = CSharpCompilation.Create("A", new[] { shared, definitionA }, references);
        var compilationB = CSharpCompilation.Create("B", new[] { shared, definitionB }, references);
        var node = shared.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>().Single();

        using var transactionA = SyntaxTreeCache<SemanticModel>.Begin(compilationA);
        using var transactionB = SyntaxTreeCache<SemanticModel>.Begin(compilationB);
        var modelA = compilationA.GetSemanticModel(definitionA).SemanticModelFor(node);
        var modelB = compilationB.GetSemanticModel(definitionB).SemanticModelFor(node);

        Assert.That(modelA?.Compilation, Is.SameAs(compilationA));
        Assert.That(modelB?.Compilation, Is.SameAs(compilationB));
        Assert.That((modelA?.GetSymbolInfo(node).Symbol as IPropertySymbol)?.Type.SpecialType, Is.EqualTo(SpecialType.System_Int32));
        Assert.That((modelB?.GetSymbolInfo(node).Symbol as IPropertySymbol)?.Type.SpecialType, Is.EqualTo(SpecialType.System_String));
    }

    [Test]
    public static async Task ValueCreatedAfterDisposeDoesNotLeakIntoNextTransaction()
    {
        var tree = CSharpSyntaxTree.ParseText("class C { }");
        var compilation = CSharpCompilation.Create("test", new[] { tree });
        using var factoryStarted = new ManualResetEventSlim();
        using var releaseFactory = new ManualResetEventSlim();
        using var transaction = SyntaxTreeCache<string>.Begin(compilation);
        var producer = Task.Run(() => SyntaxTreeCache<string>.GetOrAdd(tree, _ =>
        {
            factoryStarted.Set();
            releaseFactory.Wait();
            return "stale";
        }));

        factoryStarted.Wait();
#pragma warning disable IDISP017 // Deliberately dispose while the value factory is running.
        transaction.Dispose();
#pragma warning restore IDISP017
        releaseFactory.Set();
        Assert.That(await producer.ConfigureAwait(false), Is.EqualTo("stale"));

        using var nextTransaction = SyntaxTreeCache<string>.Begin(compilation);
        Assert.That(SyntaxTreeCache<string>.GetOrAdd(tree, _ => "fresh"), Is.EqualTo("fresh"));
    }

    [Test]
    public static void BeginNullDoesNotLeaveCachingEnabledAfterDispose()
    {
        var tree = CSharpSyntaxTree.ParseText("class C { }");
        var count = 0;

        using (SyntaxTreeCache<int>.Begin(null))
        {
            Assert.That(SyntaxTreeCache<int>.GetOrAdd(tree, _ => ++count), Is.EqualTo(1));
            Assert.That(SyntaxTreeCache<int>.GetOrAdd(tree, _ => ++count), Is.EqualTo(1));
        }

        Assert.That(SyntaxTreeCache<int>.GetOrAdd(tree, _ => ++count), Is.EqualTo(2));
        Assert.That(SyntaxTreeCache<int>.GetOrAdd(tree, _ => ++count), Is.EqualTo(3));
    }
}
