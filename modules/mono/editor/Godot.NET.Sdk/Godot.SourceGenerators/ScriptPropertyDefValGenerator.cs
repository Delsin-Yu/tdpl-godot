using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptPropertyDefValGenerator : IIncrementalGenerator, ISourceGenerator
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
            if (options.IsGodotSourceGeneratorDisabled("ScriptPropertyDefVal"))
                return;

            output.ReportDiagnostics(classInfo, GodotGeneratorKind.ScriptPropertyDefVal);

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            string uniqueHint = classInfo.HintNameBase + "_ScriptPropertyDefVal.generated";

            var source = new StringBuilder();

            if (hasNamespace)
            {
                source.Append("namespace ");
                source.Append(classNs);
                source.Append(" {\n\n");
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

            var exportedMembers = new List<GodotScriptMemberData>();

            foreach (var property in classInfo.Properties)
            {
                if (property.IsDefValMember)
                    exportedMembers.Add(property);
            }

            foreach (var field in classInfo.Fields)
            {
                if (field.IsDefValMember)
                    exportedMembers.Add(field);
            }

            // Generate GetGodotExportedProperties

            if (exportedMembers.Count > 0)
            {
                source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");

                const string DictionaryType =
                    "global::System.Collections.Generic.Dictionary<global::Godot.StringName, global::Godot.Variant>";

                source.Append("#if TOOLS\n");

                source.Append("    /// <summary>\n")
                    .Append("    /// Get the default values for all properties declared in this class.\n")
                    .Append("    /// This method is used by Godot to determine the value that will be\n")
                    .Append("    /// used by the inspector when resetting properties.\n")
                    .Append("    /// Do not call this method.\n")
                    .Append("    /// </summary>\n");

                source.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");

                source.Append("    internal new static ");
                source.Append(DictionaryType);
                source.Append(" GetGodotPropertyDefaultValues()\n    {\n");

                source.Append("        var values = new ");
                source.Append(DictionaryType);
                source.Append("(");
                source.Append(exportedMembers.Count);
                source.Append(");\n");

                foreach (var exportedMember in exportedMembers)
                {
                    string defaultValueLocalName = string.Concat("__", exportedMember.Name, "_default_value");

                    source.Append("        ");
                    source.Append(exportedMember.Type.FullName);
                    source.Append(" ");
                    source.Append(defaultValueLocalName);
                    source.Append(" = ");
                    source.Append(exportedMember.DefaultValue ?? "default");
                    source.Append(";\n");
                    source.Append("        values.Add(PropertyName.@");
                    source.Append(exportedMember.Name);
                    source.Append(", ");
                    source.AppendManagedToVariantExpr(defaultValueLocalName,
                        exportedMember.Type, exportedMember.MarshalType!.Value);
                    source.Append(");\n");
                }

                source.Append("        return values;\n");
                source.Append("    }\n");

                source.Append("#endif // TOOLS\n");

                source.Append("#pragma warning restore CS0109\n");
            }

            source.Append("}\n"); // partial class

            for (int i = 0; i < classInfo.ContainingTypes.Length; i++)
            {
                source.Append("}\n"); // outer class
            }

            if (hasNamespace)
            {
                source.Append("\n}\n");
            }

            output.AddSource(uniqueHint, SourceText.From(source.ToString(), Encoding.UTF8));
        }
    }
}
