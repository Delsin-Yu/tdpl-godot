using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators;

[Generator]
public class TrampolineCollectorDispatchGenerator : IIncrementalGenerator, ISourceGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var godotClasses = GodotScriptClassProvider.CreateProvider(context);

        context.RegisterSourceOutput(
            godotClasses.Combine(context.AnalyzerConfigOptionsProvider),
            static (sourceProductionContext, input) => Generate(
                new IncrementalGeneratorOutput(sourceProductionContext),
                input.Left,
                new AnalyzerConfigOptionsProviderSource(input.Right)));
    }

    public void Initialize(GeneratorInitializationContext context)
    {
    }

    public void Execute(GeneratorExecutionContext context)
    {
        var output = new LegacyGeneratorOutput(context);
        var options = new GeneratorExecutionContextOptions(context);

        foreach (var classInfo in GodotScriptClassProvider.CreateClassInfos(context.Compilation, context.CancellationToken))
            Generate(output, classInfo, options);
    }

    private static void Generate(
        IGodotGeneratorOutput output,
        GodotScriptClassInfo classInfo,
        IGodotGeneratorOptions options
    )
    {
        string classNs = classInfo.ClassNamespace;
        bool hasNamespace = classInfo.HasNamespace;

        string uniqueHint = classInfo.HintNameBase + "_TrampolineCollectorDispatch.generated";

        var source = new StringBuilder();

        source.Append("using Godot;\n");
        source.Append("using Godot.NativeInterop;\n");
        source.Append("\n");

        if (hasNamespace)
        {
            source.Append("namespace ");
            source.Append(classNs);
            source.Append(";\n\n");
        }

        foreach (var containingType in classInfo.ContainingTypes)
        {
            source.Append("partial ");
            source.Append(containingType.DeclarationKeyword);
            source.Append(" ");
            source.Append(containingType.MinimalQualifiedName);
            source.Append("\n{\n");
        }

        source.Append("partial class ");
        source.Append(classInfo.MinimalQualifiedName);
        source.Append("\n{\n");

        source.Append("#pragma warning disable CS0628 // Disable warning about redundant 'new' keyword\n");
        source.Append("#pragma warning disable CS0109")
            .Append(" // Disable warning about new protected member declared in sealed type\n");

        source.Append("    ").Append(classInfo.IsSealed ? "" : "protected ")
            .Append("internal new static partial class GodotInternal\n    {\n");

        const string CollectorType = "global::Godot.Bridge.TrampolineCollectors";
        const string OptionsType = "global::Godot.Bridge.TrampolineCollectionOptions";

        source.Append("        /// <summary>\n")
            .Append("        /// Collects the trampolines for all the members visible to Godot.\n")
            .Append(
                "        /// This method is used by Godot to collect the trampolines to call this class's members from the native side.\n")
            .Append("        /// Do not call this method.\n")
            .Append("        /// </summary>\n");

        source
            .Append("        public static void GetGodotClassTrampolines(")
            .Append(CollectorType).Append(" collectors, ").Append(OptionsType).Append(" options)\n        {\n");

        if (!options.IsGodotSourceGeneratorDisabled("ScriptMethods"))
        {
            source.Append("            ").Append(classInfo.FullyQualifiedNameIncludeGlobal).Append(".GodotInternal")
                .Append(".GetGodotMethodTrampolines(collectors.MethodTrampolineCollector);\n");
        }

        if (!options.IsGodotSourceGeneratorDisabled("ScriptProperties"))
        {
            source.Append("            ").Append(classInfo.FullyQualifiedNameIncludeGlobal).Append(".GodotInternal")
                .Append(".GetGodotPropertyTrampolines(collectors.PropertyTrampolineCollector);\n");
        }

        if (!options.IsGodotSourceGeneratorDisabled("ScriptSignals"))
        {
            source.Append("            ").Append(classInfo.FullyQualifiedNameIncludeGlobal).Append(".GodotInternal")
                .Append(".GetGodotRaiseSignalTrampolines(collectors.RaiseSignalTrampolineCollector);\n");
        }

        var usableBaseType = classInfo.TrampolineBaseTypeFullName;

        if (usableBaseType != null)
        {
            source
                .Append("            if (options.IncludeAncestors) {\n")
                .Append("                ").Append(usableBaseType)
                .Append(".GodotInternal.GetGodotClassTrampolines(collectors, options);\n")
                .Append("            }\n");
        }


        source.Append("        }\n");

        source.Append("    }\n"); // partial class GodotInternal

        // Generate GetGodotClassGodotInternalType
        // When GodotSharp calls `GetNestedType("GodotInternal")`, that method returns a generic type definition,
        // even though we're calling it on a constructed generic type. This is an AOT-compatible workaround.
        // This workaround should no longer be needed once assemblies and generated code are trim-compatible.
        if (classInfo.IsGenericType)
        {
            source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");
            source.Append("    private new static global::System.Type GetGodotClassGodotInternalType()\n    {\n");
            source.Append("        return typeof(GodotInternal);\n");
            source.Append("    }\n");
            source.Append("#pragma warning restore CS0109\n");
        }

        source.Append("#pragma warning restore CS0109\n");
        source.Append("#pragma warning restore CS0628\n");

        source.Append("}\n"); // partial class

        for (int i = 0; i < classInfo.ContainingTypes.Length; i++)
        {
            source.Append("}\n"); // outer class
        }

        output.AddSource(uniqueHint, SourceText.From(source.ToString(), Encoding.UTF8));
    }
}
