using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Core;

namespace Wails.Net.SourceGenerators.Tests;

public sealed class EventMetadataSourceGeneratorTests
{
    [Test]
    public async Task Generate_MultilineCss_PreservesLiteralValue()
    {
        const string css = "div {\r\n content: \"a\\b\";\n}\u2028";
        var literal = SymbolDisplay.FormatLiteral(css, quote: true);
        var (run, output, _) = GeneratorRunner.Run(
            $"namespace Demo; public static class Theme {{ public const string Css = {literal}; }}",
            new EventMetadataSourceGenerator());
        var tree = run.GeneratedTrees.Single();
        await Assert.That(tree.GetRoot().DescendantTokens().Any(t => t.ValueText == css)).IsTrue();
        await Assert.That(output.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)).IsFalse();
    }
}
