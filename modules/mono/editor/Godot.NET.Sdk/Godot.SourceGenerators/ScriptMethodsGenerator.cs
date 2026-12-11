using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptMethodsGenerator : IIncrementalGenerator, ISourceGenerator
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
            if (options.IsGodotSourceGeneratorDisabled("ScriptMethods"))
                return;

            output.ReportDiagnostics(classInfo, GodotGeneratorKind.ScriptMethods);

            bool enableExportNullChecks = options.IsGodotEnableExportNullChecks();

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            bool isInnerClass = classInfo.IsInnerClass;

            string uniqueHint = classInfo.HintNameBase + "_ScriptMethods.generated";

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

            var godotClassMethods = classInfo.Methods;

            // Collect exported properties/fields for null checks if feature is enabled
            ImmutableArray<GodotScriptNullCheckMember> exportedNonNullableGodotTypes =
                enableExportNullChecks
                    ? classInfo.NullCheckMembers
                    : ImmutableArray<GodotScriptNullCheckMember>.Empty;

            source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");

            source.Append("    /// <summary>\n")
                .Append("    /// Cached StringNames for the methods contained in this class, for fast lookup.\n")
                .Append("    /// </summary>\n");

            source.Append("    public new class MethodName : ")
                .Append(classInfo.BaseTypeFullName)
                .Append(".MethodName {\n");

            // Generate cached StringNames for methods and properties, for fast lookup

            var distinctMethodNames = godotClassMethods
                .Select(m => m.Name)
                .Distinct()
                .ToArray();

            foreach (string methodName in distinctMethodNames)
            {
                source.Append("        /// <summary>\n")
                    .Append("        /// Cached name for the '")
                    .Append(methodName)
                    .Append("' method.\n")
                    .Append("        /// </summary>\n");

                source.Append("        public new static readonly global::Godot.StringName @");
                source.Append(methodName);
                source.Append(" = \"");
                source.Append(methodName);
                source.Append("\";\n");
            }

            source.Append("    }\n"); // end of class MethodName

            // Generate GetGodotMethodList

            if (godotClassMethods.Length > 0)
            {
                const string ListType = "global::System.Collections.Generic.List<global::Godot.Bridge.MethodInfo>";

                source.Append("    /// <summary>\n")
                    .Append("    /// Get the method information for all the methods declared in this class.\n")
                    .Append("    /// This method is used by Godot to register the available methods in the editor.\n")
                    .Append("    /// Do not call this method.\n")
                    .Append("    /// </summary>\n");

                source.Append(
                    "    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");

                source.Append("    internal new static ")
                    .Append(ListType)
                    .Append(" GetGodotMethodList()\n    {\n");

                source.Append("        var methods = new ")
                    .Append(ListType)
                    .Append("(")
                    .Append(godotClassMethods.Length)
                    .Append(");\n");

                foreach (var method in godotClassMethods)
                {
                    AppendMethodInfo(source, method.Info);
                }

                source.Append("        return methods;\n");
                source.Append("    }\n");
            }

            source.Append("    ").Append(classInfo.IsSealed ? "" : "protected ")
                .Append("internal new static partial class GodotInternal\n    {\n");

            // Generate GetGodotMethodTrampolines
            {
                const string CollectorType = "global::Godot.Bridge.MethodTrampolineCollector";

                source.Append("        public static void GetGodotMethodTrampolines(")
                    .Append(CollectorType).Append(" collector)\n        {\n");

                foreach (var method in godotClassMethods)
                {
                    GenerateMethodTrampoline(classInfo, method, source);
                    AppendMethodTrampoline(source, method);
                }

                source.Append("        }\n");
            }

            source.Append("    }\n"); // partial class GodotInternal

            // Generate ValidateExportedProperties

            bool needsExportValidationHelper = false;

            if (exportedNonNullableGodotTypes.Length > 0)
            {
                source.Append("    /// <inheritdoc/>\n");
                source.Append("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");
                source.Append("    protected override void ValidateExportedProperties()\n    {\n");

                needsExportValidationHelper = GenerateNullChecksForValidation(source, exportedNonNullableGodotTypes);

                source.Append("        base.ValidateExportedProperties();\n");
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

            if (needsExportValidationHelper)
            {
                AppendGeneratedExportValidationHelper(source);
            }

            output.AddSource(uniqueHint, SourceText.From(source.ToString(), Encoding.UTF8));
        }

        private static void AppendMethodInfo(StringBuilder source, MethodInfo methodInfo)
        {
            source.Append("        methods.Add(new(name: MethodName.@")
                .Append(methodInfo.Name)
                .Append(", returnVal: ");

            AppendPropertyInfo(source, methodInfo.ReturnVal);

            source.Append(", flags: (global::Godot.MethodFlags)")
                .Append((int)methodInfo.Flags)
                .Append(", arguments: ");

            if (methodInfo.Arguments is { Length: > 0 })
            {
                source.Append("new() { ");

                foreach (var param in methodInfo.Arguments)
                {
                    AppendPropertyInfo(source, param);

                    // C# allows colon after the last element
                    source.Append(", ");
                }

                source.Append(" }");
            }
            else
            {
                source.Append("null");
            }

            source.Append(", defaultArguments: null));\n");
        }

        private static void AppendPropertyInfo(StringBuilder source, PropertyInfo propertyInfo)
        {
            source.Append("new(type: (global::Godot.Variant.Type)")
                .Append((int)propertyInfo.Type)
                .Append(", name: \"")
                .Append(propertyInfo.Name)
                .Append("\", hint: (global::Godot.PropertyHint)")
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

            source.Append(")");
        }

        private static void AppendMethodTrampoline(StringBuilder source, GodotScriptMethodData method)
        {
            string methodName = method.Name;
            int parameterCount = method.Parameters.Length;
            bool isStatic = method.IsStatic;

            source.Append("            var aux_delegate_")
                .Append(parameterCount).Append("_").Append(methodName)
                .Append(" = ")
                .Append("trampoline_")
                .Append(parameterCount).Append("_").Append(methodName)
                .Append(";\n");

            DoAppendTrampoline(source, methodName, parameterCount, isStatic);

            if (method.OverriddenTypeFullName != null)
            {
                DoAppendTrampoline(source, methodName, parameterCount, isStatic, method.OverriddenTypeFullName);
            }

            static void DoAppendTrampoline(StringBuilder source,
                string methodName, int parameterCount,
                bool isStatic, string? overriddenContainingType = null)
            {
                source.Append("            collector.TryAdd(new(");

                if (overriddenContainingType != null)
                    source.Append(overriddenContainingType).Append(".");

                source.Append("MethodName.@")
                    .Append(methodName).Append(", ").Append(parameterCount)
                    .Append("), new(");

                source.Append("aux_delegate_")
                    .Append(parameterCount).Append("_").Append(methodName)
                    .Append(".Method.MethodHandle.GetFunctionPointer()");

                source.Append(", isStatic: ").Append(isStatic ? "true" : "false");
                source.Append("));\n");
            }
        }

        private static bool GenerateNullChecksForValidation(
            StringBuilder source,
            ImmutableArray<GodotScriptNullCheckMember> exportedNonNullableGodotTypes
        )
        {
            bool needsExportValidationHelper = false;

            foreach (var member in exportedNonNullableGodotTypes)
            {
                string memberName = member.Name;

                source.Append("        ");

                if (member.IsString)
                {
                    // For string, initialize with string.Empty instead of throwing
                    source.Append($"this.{memberName} ??= string.Empty;\n");
                }
                else if (member.IsStringName)
                {
                    // For StringName, initialize with new StringName() instead of throwing
                    source.Append($"this.{memberName} ??= new global::Godot.StringName();\n");
                }
                else if (member.IsPackedArray)
                {
                    // For packed arrays, initialize with Array.Empty instead of throwing
                    source.Append($"this.{memberName} ??= global::System.Array.Empty<");

                    source.Append(member.ArrayElementFullName);
                    source.Append(">();\n");
                }
                else
                {
                    // For other types (Node, Resource, Collections), validate via file-local helper
                    needsExportValidationHelper = true;
                    source.Append($"GeneratedExportValidation.ValidateExportedMemberNotNull(this.{memberName}, \"{memberName}\");\n");
                }
            }

            return needsExportValidationHelper;
        }

        private static void AppendGeneratedExportValidationHelper(StringBuilder source)
        {
            source.Append("\n#nullable enable\n");
            source.Append("file static class GeneratedExportValidation\n{\n");
            source.Append("    public static void ValidateExportedMemberNotNull(object? value, string memberName)\n    {\n");
            source.Append("        if (value is not null)\n");
            source.Append("            return;\n\n");
            source.Append("        if (global::Godot.Engine.IsEditorHint())\n");
            source.Append("            global::Godot.GD.PushError($\"Exported member '{memberName}' is null.\");\n");
            source.Append("        else\n");
            source.Append("            global::System.ArgumentNullException.ThrowIfNull(value, memberName);\n");
            source.Append("    }\n");
            source.Append("}\n");
            source.Append("#nullable restore\n");
        }

        private static void GenerateMethodTrampoline(
            GodotScriptClassInfo classInfo,
            GodotScriptMethodData method,
            StringBuilder source
        )
        {
            string methodName = method.Name;
            int parameterCount = method.Parameters.Length;

            bool isStaticMethod = method.IsStatic;

            source
                .Append("            static godot_variant trampoline_")
                .Append(parameterCount).Append("_").Append(methodName)
                .Append("(object godotObject, NativeVariantPtrArgs args, ")
                .Append("ref godot_variant_call_error callError)\n            {\n");

            source.Append("                if (args.Count != ");
            source.Append(parameterCount);
            source.Append(") {\n");
            source.Append("                    callError = ")
                .Append("godot_variant_call_error.CreateInvalidArgumentCountError(expected: ")
                .Append(parameterCount).Append(", provided: args.Count);\n");
            source.Append("                    return default;\n");
            source.Append("                }\n");

            if (method.HasReturn)
                source.Append("                var callRet = ");
            else
                source.Append("                ");

            if (!isStaticMethod)
                source.Append("((").Append(method.CastTypeFullName).Append(")godotObject).");
            source.Append("@");
            source.Append(methodName);
            source.Append("(");

            for (int i = 0; i < method.Parameters.Length; i++)
            {
                if (i != 0)
                    source.Append(", ");

                source.AppendNativeVariantToManagedExpr(("args[", i, "]"),
                    method.Parameters[i].Type, method.Parameters[i].MarshalType);
            }

            source.Append(");\n");

            if (method.HasReturn)
            {
                source.Append("                return ");
                source.AppendManagedToNativeVariantExpr("callRet",
                    method.ReturnType, method.ReturnMarshalType);
                source.Append(";\n");
            }
            else
            {
                source.Append("                return default;\n");
            }

            source.Append("            }\n");
        }
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public class NullabilitySuppressor : DiagnosticSuppressor
    {
        private static readonly SuppressionDescriptor _suppressionMessage =
            new(
                id: "GDSPR001",
                suppressedDiagnosticId: "CS8618",
                justification: "Member's nullability has been checked by Godot when initialized."
            );

        public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions =>
            ImmutableArray.Create(_suppressionMessage);

        public override void ReportSuppressions(SuppressionAnalysisContext context)
        {
            // Check if the feature is enabled
            var enableExportNullChecks = context.IsGodotEnableExportNullChecks();

            if (!enableExportNullChecks)
                return;

            foreach (var diagnostic in context.ReportedDiagnostics)
            {
                if (diagnostic.Id != "CS8618")
                    continue;

                // Get the symbol that triggered the diagnostic
                var syntaxTree = diagnostic.Location.SourceTree;
                if (syntaxTree == null)
                    continue;

                var semanticModel = context.GetSemanticModel(syntaxTree);
                var root = syntaxTree.GetRoot(context.CancellationToken);
                var node = root.FindNode(diagnostic.Location.SourceSpan);

                // Check if the diagnostic is on a constructor
                if (node is ConstructorDeclarationSyntax ctorDecl)
                {
                    var ctorSymbol = semanticModel.GetDeclaredSymbol(ctorDecl, context.CancellationToken);
                    if (ctorSymbol == null)
                        continue;

                    var containingType = ctorSymbol.ContainingType;
                    if (containingType == null || !containingType.InheritsFrom("GodotSharp", GodotClasses.GodotObject))
                        continue;

                    // Check if the containing type has any exported non-nullable Godot types
                    // that would trigger CS8618 on the constructor
                    bool hasExportedNonNullableMembers = containingType.GetMembers()
                        .Where(m => m is IPropertySymbol or IFieldSymbol)
                        .Any(m =>
                        {
                            ITypeSymbol? memberType = m switch
                            {
                                IPropertySymbol prop => prop.Type,
                                IFieldSymbol field => field.Type,
                                _ => null
                            };

                            return memberType != null && NullableUtils.IsExportedNonNullableGodotType(m, memberType, syntaxTree2 => context.GetSemanticModel(syntaxTree2), requireNullableContext: false);
                        });

                    if (hasExportedNonNullableMembers)
                    {
                        context.ReportSuppression(Suppression.Create(_suppressionMessage, diagnostic));
                    }

                    continue;
                }

                // Try to get the member symbol (property or field)
                ISymbol? memberSymbol = null;

                if (node is PropertyDeclarationSyntax propertyDecl)
                {
                    memberSymbol = semanticModel.GetDeclaredSymbol(propertyDecl, context.CancellationToken);
                }
                else if (node is VariableDeclaratorSyntax variableDecl)
                {
                    memberSymbol = semanticModel.GetDeclaredSymbol(variableDecl, context.CancellationToken);
                }

                if (memberSymbol == null)
                    continue;

                // Get the type symbol
                ITypeSymbol? memberType = null;
                if (memberSymbol is IPropertySymbol propertySymbol)
                {
                    memberType = propertySymbol.Type;
                }
                else if (memberSymbol is IFieldSymbol fieldSymbol)
                {
                    memberType = fieldSymbol.Type;
                }

                if (memberType == null)
                    continue;

                // Check if this is an exported non-nullable Godot type
                if (NullableUtils.IsExportedNonNullableGodotType(memberSymbol, memberType, syntaxTree2 => context.GetSemanticModel(syntaxTree2), requireNullableContext: false))
                {
                    // Check if the containing type is a Godot script class
                    var containingType = memberSymbol.ContainingType;
                    if (containingType != null && containingType.InheritsFrom("GodotSharp", GodotClasses.GodotObject))
                    {
                        context.ReportSuppression(Suppression.Create(_suppressionMessage, diagnostic));
                    }
                }
            }
        }
    }
}
