using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptSerializationGenerator : IIncrementalGenerator, ISourceGenerator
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
            if (options.IsGodotSourceGeneratorDisabled("ScriptSerialization"))
                return;

            output.ReportDiagnostics(classInfo, GodotGeneratorKind.ScriptSerialization);

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            string uniqueHint = classInfo.HintNameBase + "_ScriptSerialization.generated";

            var source = new StringBuilder();

            source.Append("using Godot;\n");
            source.Append("using Godot.NativeInterop;\n");
            source.Append("\n");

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

            source.Append("    /// <inheritdoc/>\n");
            source.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
            source.Append(
                "    protected override void SaveGodotObjectData(global::Godot.Bridge.GodotSerializationInfo info)\n    {\n");
            source.Append("        base.SaveGodotObjectData(info);\n");

            // Save properties

            foreach (var property in classInfo.Properties)
            {
                if (!property.IsSerializationMember)
                    continue;

                string propertyName = property.Name;

                source.Append("        info.AddProperty(PropertyName.@")
                    .Append(propertyName)
                    .Append(", ")
                    .AppendManagedToVariantExpr(("this.@", propertyName),
                        property.Type, property.MarshalType!.Value)
                    .Append(");\n");
            }

            // Save fields

            foreach (var field in classInfo.Fields)
            {
                if (!field.IsSerializationMember)
                    continue;

                string fieldName = field.Name;

                source.Append("        info.AddProperty(PropertyName.@")
                    .Append(fieldName)
                    .Append(", ")
                    .AppendManagedToVariantExpr(("this.@", fieldName),
                        field.Type, field.MarshalType!.Value)
                    .Append(");\n");
            }

            // Save signal events

            foreach (var signalDelegate in classInfo.Signals)
            {
                if (!signalDelegate.HasInvokeData)
                    continue;

                string signalName = signalDelegate.Name!;

                source.Append("        info.AddSignalEventDelegate(SignalName.@")
                    .Append(signalName)
                    .Append(", this.backing_")
                    .Append(signalName)
                    .Append(");\n");
            }

            source.Append("    }\n");

            source.Append("    /// <inheritdoc/>\n");
            source.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
            source.Append(
                "    protected override void RestoreGodotObjectData(global::Godot.Bridge.GodotSerializationInfo info)\n    {\n");
            source.Append("        base.RestoreGodotObjectData(info);\n");

            // Restore properties

            foreach (var property in classInfo.Properties)
            {
                if (!property.IsSerializationMember)
                    continue;

                string propertyName = property.Name;

                source.Append("        if (info.TryGetProperty(PropertyName.@")
                    .Append(propertyName)
                    .Append(", out var _value_")
                    .Append(propertyName)
                    .Append("))\n")
                    .Append("            this.@")
                    .Append(propertyName)
                    .Append(" = ")
                    .AppendVariantToManagedExpr(("_value_", propertyName),
                        property.Type, property.MarshalType!.Value)
                    .Append(";\n");
            }

            // Restore fields

            foreach (var field in classInfo.Fields)
            {
                if (!field.IsSerializationMember)
                    continue;

                string fieldName = field.Name;

                source.Append("        if (info.TryGetProperty(PropertyName.@")
                    .Append(fieldName)
                    .Append(", out var _value_")
                    .Append(fieldName)
                    .Append("))\n")
                    .Append("            this.@")
                    .Append(fieldName)
                    .Append(" = ")
                    .AppendVariantToManagedExpr(("_value_", fieldName),
                        field.Type, field.MarshalType!.Value)
                    .Append(";\n");
            }

            // Restore signal events

            foreach (var signalDelegate in classInfo.Signals)
            {
                if (!signalDelegate.HasInvokeData)
                    continue;

                string signalName = signalDelegate.Name!;
                string signalDelegateQualifiedName = signalDelegate.DelegateFullName;

                source.Append("        if (info.TryGetSignalEventDelegate<")
                    .Append(signalDelegateQualifiedName)
                    .Append(">(SignalName.@")
                    .Append(signalName)
                    .Append(", out var _value_")
                    .Append(signalName)
                    .Append("))\n")
                    .Append("            this.backing_")
                    .Append(signalName)
                    .Append(" = _value_")
                    .Append(signalName)
                    .Append(";\n");
            }

            source.Append("    }\n");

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
