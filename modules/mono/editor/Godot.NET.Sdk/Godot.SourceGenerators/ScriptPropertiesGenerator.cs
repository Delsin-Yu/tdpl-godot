using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptPropertiesGenerator : IIncrementalGenerator, ISourceGenerator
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
            if (options.IsGodotSourceGeneratorDisabled("ScriptProperties"))
                return;

            output.ReportDiagnostics(classInfo, GodotGeneratorKind.ScriptProperties);

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            string uniqueHint = classInfo.HintNameBase + "_ScriptProperties.generated";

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

            var godotClassProperties = new List<GodotScriptMemberData>();

            foreach (var property in classInfo.Properties)
            {
                if (property.IsRegistrationMember)
                    godotClassProperties.Add(property);
            }

            var godotClassFields = new List<GodotScriptMemberData>();

            foreach (var field in classInfo.Fields)
            {
                if (field.IsRegistrationMember)
                    godotClassFields.Add(field);
            }

            source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");

            source.Append("    /// <summary>\n")
                .Append(
                    "    /// Cached StringNames for the properties and fields contained in this class, for fast lookup.\n")
                .Append("    /// </summary>\n");

            source.Append("    public new class PropertyName : ")
                .Append(classInfo.BaseTypeFullName)
                .Append(".PropertyName {\n");

            // Generate cached StringNames for methods and properties, for fast lookup

            foreach (var property in godotClassProperties)
            {
                string propertyName = property.Name;

                source.Append("        /// <summary>\n")
                    .Append("        /// Cached name for the '")
                    .Append(propertyName)
                    .Append("' property.\n")
                    .Append("        /// </summary>\n");

                source.Append("        public new static readonly global::Godot.StringName @");
                source.Append(propertyName);
                source.Append(" = \"");
                source.Append(propertyName);
                source.Append("\";\n");
            }

            foreach (var field in godotClassFields)
            {
                string fieldName = field.Name;

                source.Append("        /// <summary>\n")
                    .Append("        /// Cached name for the '")
                    .Append(fieldName)
                    .Append("' field.\n")
                    .Append("        /// </summary>\n");

                source.Append("        public new static readonly global::Godot.StringName @");
                source.Append(fieldName);
                source.Append(" = \"");
                source.Append(fieldName);
                source.Append("\";\n");
            }

            source.Append("    }\n"); // end of class PropertyName

            source.Append("    ").Append(classInfo.IsSealed ? "" : "protected ")
                .Append("internal new static partial class GodotInternal\n    {\n");

            // Generate GetGodotPropertyTrampolines
            {
                const string CollectorType = "global::Godot.Bridge.PropertyTrampolineCollector";

                source.Append("        public static void GetGodotPropertyTrampolines(")
                    .Append(CollectorType).Append(" collector)\n        {\n");

                // Generate trampolines

                foreach (var property in godotClassProperties)
                {
                    if (!property.SymbolIsWriteOnly)
                    {
                        GeneratePropertyGetterTrampoline(classInfo, property, source);
                    }

                    if (!property.IsReadOnlyOrInitOnly)
                    {
                        GeneratePropertySetterTrampoline(classInfo, property, source);
                    }
                }

                foreach (var field in godotClassFields)
                {
                    GeneratePropertyGetterTrampoline(classInfo, field, source);

                    if (!field.SymbolIsReadOnly)
                    {
                        GeneratePropertySetterTrampoline(classInfo, field, source);
                    }
                }

                // Append trampolines

                foreach (var property in godotClassProperties)
                {
                    AppendPropertyTrampolines(source, property.Name,
                        hasGetter: !property.SymbolIsWriteOnly,
                        hasSetter: !property.IsReadOnlyOrInitOnly);
                }

                foreach (var field in godotClassFields)
                {
                    AppendPropertyTrampolines(source, field.Name,
                        hasGetter: true,
                        hasSetter: !field.SymbolIsReadOnly);
                }

                source.Append("        }\n");
            }

            source.Append("    }\n"); // partial class GodotInternal

            if (godotClassProperties.Count > 0 || godotClassFields.Count > 0)
            {
                // Generate GetGodotPropertyList

                const string DictionaryType =
                    "global::System.Collections.Generic.List<global::Godot.Bridge.PropertyInfo>";

                source.Append("    /// <summary>\n")
                    .Append("    /// Get the property information for all the properties declared in this class.\n")
                    .Append(
                        "    /// This method is used by Godot to register the available properties in the editor.\n")
                    .Append("    /// Do not call this method.\n")
                    .Append("    /// </summary>\n");

                source.Append(
                    "    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");

                source.Append("    internal new static ")
                    .Append(DictionaryType)
                    .Append(" GetGodotPropertyList()\n    {\n");

                source.Append("        var properties = new ")
                    .Append(DictionaryType)
                    .Append("();\n");

                // To retain the definition order (and display categories correctly), we want to
                //  iterate over fields and properties at the same time, sorted by line number.
                var godotClassPropertiesAndFields = godotClassProperties
                    .Concat(godotClassFields)
                    .OrderBy(member => member.SourcePath)
                    .ThenBy(member => member.SourceStartLine);

                foreach (var member in godotClassPropertiesAndFields)
                {
                    foreach (var groupingInfo in member.GroupingInfos)
                        AppendGroupingPropertyInfo(source, groupingInfo);

                    if (member.PropertyInfo is not { } propertyInfo)
                        continue;

                    AppendPropertyInfo(source, propertyInfo);
                }

                source.Append("        return properties;\n");
                source.Append("    }\n");
            }

            source.Append("#pragma warning restore CS0109\n");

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

        private static void AppendPropertyTrampolines(StringBuilder source,
            string propertyMemberName, bool hasGetter, bool hasSetter)
        {
            if (hasGetter)
            {
                source.Append("            var aux_delegate_get_").Append(propertyMemberName)
                    .Append(" = ")
                    .Append("trampoline_get_").Append(propertyMemberName)
                    .Append(";\n");
            }

            if (hasSetter)
            {
                source.Append("            var aux_delegate_set_").Append(propertyMemberName)
                    .Append(" = ")
                    .Append("trampoline_set_").Append(propertyMemberName)
                    .Append(";\n");
            }

            source.Append("            collector.TryAdd(PropertyName.@")
                .Append(propertyMemberName)
                .Append(", new(");

            if (hasGetter)
            {
                source.Append("aux_delegate_get_").Append(propertyMemberName)
                    .Append(".Method.MethodHandle.GetFunctionPointer()");
            }
            else
            {
                source.Append("global::System.IntPtr.Zero");
            }

            source.Append("), new(");

            if (hasSetter)
            {
                source.Append("aux_delegate_set_").Append(propertyMemberName)
                    .Append(".Method.MethodHandle.GetFunctionPointer()");
            }
            else
            {
                source.Append("global::System.IntPtr.Zero");
            }

            source.Append("));\n");
        }

        private static void GeneratePropertyGetterTrampoline(
            GodotScriptClassInfo classInfo,
            GodotScriptMemberData property,
            StringBuilder source
        )
        {
            source
                .Append("            static godot_variant trampoline_get_").Append(property.Name)
                .Append("(object godotObject)\n            {\n");

            source
                .Append("                var ret = ((").Append(classInfo.FullyQualifiedNameIncludeGlobal)
                .Append(")godotObject).@")
                .Append(property.Name).Append(";\n");
            source
                .Append("                return ")
                .AppendManagedToNativeVariantExpr("ret", property.Type, property.MarshalType!.Value)
                .Append(";\n");

            source.Append("            }\n");
        }

        private static void GeneratePropertySetterTrampoline(
            GodotScriptClassInfo classInfo,
            GodotScriptMemberData property,
            StringBuilder source
        )
        {
            source
                .Append("            static void trampoline_set_").Append(property.Name)
                .Append("(object godotObject, in godot_variant value)\n            {\n");

            source
                .Append("                ((").Append(classInfo.FullyQualifiedNameIncludeGlobal)
                .Append(")godotObject).@")
                .Append(property.Name)
                .Append(" = ")
                .AppendNativeVariantToManagedExpr("value", property.Type, property.MarshalType!.Value)
                .Append(";\n");

            source.Append("            }\n");
        }

        private static void AppendGroupingPropertyInfo(StringBuilder source, PropertyInfo propertyInfo)
        {
            source.Append("        properties.Add(new(type: (global::Godot.Variant.Type)")
                .Append((int)VariantType.Nil)
                .Append(", name: \"")
                .Append(propertyInfo.Name)
                .Append("\", hint: (global::Godot.PropertyHint)")
                .Append((int)PropertyHint.None)
                .Append(", hintString: \"")
                .Append(propertyInfo.HintString)
                .Append("\", usage: (global::Godot.PropertyUsageFlags)")
                .Append((int)propertyInfo.Usage)
                .Append(", exported: true));\n");
        }

        private static void AppendPropertyInfo(StringBuilder source, PropertyInfo propertyInfo)
        {
            source.Append("        properties.Add(new(type: (global::Godot.Variant.Type)")
                .Append((int)propertyInfo.Type)
                .Append(", name: PropertyName.@")
                .Append(propertyInfo.Name)
                .Append(", hint: (global::Godot.PropertyHint)")
                .Append((int)propertyInfo.Hint)
                .Append(", hintString: \"")
                .Append(propertyInfo.HintString)
                .Append("\", usage: (global::Godot.PropertyUsageFlags)")
                .Append((int)propertyInfo.Usage)
                .Append(", exported: ")
                .Append(propertyInfo.Exported ? "true" : "false");
            if (propertyInfo.ClassName != null)
            {
                source.Append(", className: new global::Godot.StringName(\"")
                    .Append(propertyInfo.ClassName)
                    .Append("\")");
            }
            source.Append("));\n");
        }
    }
}
