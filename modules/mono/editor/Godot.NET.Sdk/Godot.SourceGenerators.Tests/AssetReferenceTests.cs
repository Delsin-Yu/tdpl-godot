using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Godot.SourceGenerators.Tests;

public class AssetReferenceTests
{
    private const string TestSource = """
        #nullable enable
        using Godot;
        using Godot.Collections;

        namespace TestNamespace;

        [GlobalClass]
        public partial class CustomItemModel : Resource
        {
            [Export] public string DisplayName { get; set; } = "";
        }

        public partial class AssetRefHolder : Node
        {
            [Export] public AssetReference<Texture2D> Icon { get; private set; }
            [Export] public AssetReference<CustomItemModel> ItemRef { get; private set; } = AssetReference<CustomItemModel>.Empty;
            [Export] public Array<AssetReference<PackedScene>> SceneRefs { get; private set; } = new();
            [Export] public AssetReference<AudioStream>[] AudioRefs { get; private set; } = System.Array.Empty<AssetReference<AudioStream>>();
            [Export] public Dictionary<string, AssetReference<CustomItemModel>> NamedItems { get; private set; } = new();
        }
        """;

    [Fact]
    public async Task ExportAssetReference_GeneratesExpectedPropertyInfosAndCompilesCleanly()
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp12);
        var syntaxTree = CSharpSyntaxTree.ParseText(TestSource, parseOptions);

        var references = new MetadataReference[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.ComponentModel.EditorBrowsableAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Godot.GodotObject).Assembly.Location),
        };

        var runtimeDir = System.IO.Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var extraRefs = new[] { "System.Runtime.dll", "System.Collections.dll", "netstandard.dll" }
            .Select(name => System.IO.Path.Combine(runtimeDir, name))
            .Where(System.IO.File.Exists)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));

        var compilation = CSharpCompilation.Create(
            "AssetRefTestAssembly",
            new[] { syntaxTree },
            references.Concat(extraRefs),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        ISourceGenerator[] generators =
        {
            new ScriptPropertiesGenerator(),
            new ScriptPropertyDefValGenerator(),
            new ScriptSerializationGenerator(),
            new ScriptMethodsGenerator(),
        };

        GeneratorDriver driver = CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics);

        Assert.Empty(generatorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));

        var compileErrors = outputCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        Assert.Empty(compileErrors);

        var runResult = driver.GetRunResult();
        var propsGenerated = runResult.GeneratedTrees
            .Single(t => t.FilePath.EndsWith("TestNamespace.AssetRefHolder_ScriptProperties.generated.cs"))
            .GetText()
            .ToString();

        // Single built-in resource AssetReference<Texture2D>
        Assert.Contains("type: (global::Godot.Variant.Type)4, name: PropertyName.@Icon, hint: (global::Godot.PropertyHint)45, hintString: \"Texture2D\"", propsGenerated);
        // Single custom [GlobalClass] resource AssetReference<CustomItemModel>
        Assert.Contains("type: (global::Godot.Variant.Type)4, name: PropertyName.@ItemRef, hint: (global::Godot.PropertyHint)45, hintString: \"CustomItemModel\"", propsGenerated);
        // Array<AssetReference<PackedScene>>
        Assert.Contains("type: (global::Godot.Variant.Type)28, name: PropertyName.@SceneRefs, hint: (global::Godot.PropertyHint)23, hintString: \"4/45:PackedScene\"", propsGenerated);
        // AssetReference<AudioStream>[]
        Assert.Contains("type: (global::Godot.Variant.Type)28, name: PropertyName.@AudioRefs, hint: (global::Godot.PropertyHint)23, hintString: \"4/45:AudioStream\"", propsGenerated);
        // Dictionary<string, AssetReference<CustomItemModel>>
        Assert.Contains("type: (global::Godot.Variant.Type)27, name: PropertyName.@NamedItems, hint: (global::Godot.PropertyHint)23, hintString: \"4/0:;4/45:CustomItemModel\"", propsGenerated);

        // Verify MustBeVariantAnalyzer reports zero diagnostics on Array<AssetReference<T>> and Dictionary<string, AssetReference<T>>
        var analyzerCompilation = compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new MustBeVariantAnalyzer()));
        var analyzerDiags = await analyzerCompilation.GetAnalyzerDiagnosticsAsync();
        Assert.Empty(analyzerDiags);
    }
}
