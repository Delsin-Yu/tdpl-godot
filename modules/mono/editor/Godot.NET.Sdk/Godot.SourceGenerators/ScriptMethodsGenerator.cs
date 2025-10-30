using System.Collections.Generic;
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
    public class ScriptMethodsGenerator : ISourceGenerator
    {
        public void Initialize(GeneratorInitializationContext context)
        {
        }

        public void Execute(GeneratorExecutionContext context)
        {
            if (context.IsGodotSourceGeneratorDisabled("ScriptMethods"))
                return;

            bool enableExportNullChecks = context.IsGodotEnableExportNullChecks();

            INamedTypeSymbol[] godotClasses = context
                .Compilation.SyntaxTrees
                .SelectMany(tree =>
                    tree.GetRoot().DescendantNodes()
                        .OfType<ClassDeclarationSyntax>()
                        .SelectGodotScriptClasses(context.Compilation)
                        // Report and skip non-partial classes
                        .Where(x =>
                        {
                            if (x.cds.IsPartial())
                            {
                                if (x.cds.IsNested() && !x.cds.AreAllOuterTypesPartial(out _))
                                {
                                    return false;
                                }

                                return true;
                            }

                            return false;
                        })
                        .Select(x => x.symbol)
                )
                .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
                .ToArray();

            if (godotClasses.Length > 0)
            {
                var typeCache = new MarshalUtils.TypeCache(context.Compilation);

                foreach (var godotClass in godotClasses)
                {
                    VisitGodotScriptClass(context, typeCache, godotClass, enableExportNullChecks);
                }
            }
        }

        private class MethodOverloadEqualityComparer : IEqualityComparer<GodotMethodData>
        {
            public bool Equals(GodotMethodData x, GodotMethodData y)
                => x.ParamTypes.Length == y.ParamTypes.Length && x.Method.Name == y.Method.Name;

            public int GetHashCode(GodotMethodData obj)
            {
                unchecked
                {
                    return (obj.ParamTypes.Length.GetHashCode() * 397) ^ obj.Method.Name.GetHashCode();
                }
            }
        }

        private static void VisitGodotScriptClass(
            GeneratorExecutionContext context,
            MarshalUtils.TypeCache typeCache,
            INamedTypeSymbol symbol,
            bool enableExportNullChecks
        )
        {
            INamespaceSymbol namespaceSymbol = symbol.ContainingNamespace;
            string classNs = namespaceSymbol != null && !namespaceSymbol.IsGlobalNamespace
                ? namespaceSymbol.FullQualifiedNameOmitGlobal()
                : string.Empty;
            bool hasNamespace = classNs.Length != 0;

            bool isInnerClass = symbol.ContainingType != null;

            string uniqueHint = symbol.FullQualifiedNameOmitGlobal().SanitizeQualifiedNameForUniqueHint()
                                + "_ScriptMethods.generated";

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

            if (isInnerClass)
            {
                var containingType = symbol.ContainingType;
                AppendPartialContainingTypeDeclarations(containingType);

                void AppendPartialContainingTypeDeclarations(INamedTypeSymbol? containingType)
                {
                    if (containingType == null)
                        return;

                    AppendPartialContainingTypeDeclarations(containingType.ContainingType);

                    source.Append("partial ");
                    source.Append(containingType.GetDeclarationKeyword());
                    source.Append(" ");
                    source.Append(containingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                    source.Append("\n{\n");
                }
            }

            source.Append("partial class ");
            source.Append(symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            source.Append("\n{\n");

            var members = symbol.GetMembers();

            var methodSymbols = members
                .Where(s => s.Kind == SymbolKind.Method && !s.IsImplicitlyDeclared)
                .Cast<IMethodSymbol>()
                .Where(m => !m.GetAttributes()
                    .Any(a => a.AttributeClass?.IsGodotIgnoreMemberAttribute() ?? false))
                .Where(m => m.MethodKind == MethodKind.Ordinary);

            var godotClassMethods = methodSymbols.WhereHasGodotCompatibleSignature(typeCache)
                .Distinct(new MethodOverloadEqualityComparer())
                .ToArray();

            // Collect exported properties/fields for null checks if feature is enabled
            List<(string Name, ITypeSymbol Type)>? exportedNonNullableGodotTypes = null;
            if (enableExportNullChecks)
            {
                exportedNonNullableGodotTypes = new List<(string, ITypeSymbol)>();

                // Collect exported properties
                var propertySymbols = members
                    .Where(s => !s.IsStatic && s.Kind == SymbolKind.Property)
                    .Cast<IPropertySymbol>();

                foreach (var property in propertySymbols)
                {
                    if (NullableUtils.IsExportedNonNullableGodotType(property, property.Type, syntaxTree => context.Compilation.GetSemanticModel(syntaxTree)))
                    {
                        exportedNonNullableGodotTypes.Add((property.Name, property.Type));
                    }
                }

                // Collect exported fields
                var fieldSymbols = members
                    .Where(s => !s.IsStatic && s is { Kind: SymbolKind.Field, IsImplicitlyDeclared: false })
                    .Cast<IFieldSymbol>();

                foreach (var field in fieldSymbols)
                {
                    if (NullableUtils.IsExportedNonNullableGodotType(field, field.Type, syntaxTree => context.Compilation.GetSemanticModel(syntaxTree)))
                    {
                        exportedNonNullableGodotTypes.Add((field.Name, field.Type));
                    }
                }
            }

            source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");

            source.Append("    /// <summary>\n")
                .Append("    /// Cached StringNames for the methods contained in this class, for fast lookup.\n")
                .Append("    /// </summary>\n");

            source.Append("    public new class MethodName : ")
                .Append(symbol.BaseType!.FullQualifiedNameIncludeGlobal())
                .Append(".MethodName {\n");

            // Generate cached StringNames for methods and properties, for fast lookup

            var distinctMethodNames = godotClassMethods
                .Select(m => m.Method.Name)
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
                    var methodInfo = DetermineMethodInfo(method);
                    AppendMethodInfo(source, methodInfo);
                }

                source.Append("        return methods;\n");
                source.Append("    }\n");
            }

            source.Append("    ").Append(symbol.IsSealed ? "" : "protected ")
                .Append("internal new static partial class GodotInternal\n    {\n");

            // Generate GetGodotMethodTrampolines
            {
                const string CollectorType = "global::Godot.Bridge.MethodTrampolineCollector";

                source.Append("        public static void GetGodotMethodTrampolines(")
                    .Append(CollectorType).Append(" collector)\n        {\n");

                foreach (var method in godotClassMethods)
                {
                    GenerateMethodTrampoline(symbol, method, source);
                    AppendMethodTrampoline(source, method);
                }

                source.Append("        }\n");
            }

            source.Append("    }\n"); // partial class GodotInternal

            // Generate ValidateExportedProperties

            bool needsExportValidationHelper = false;

            if (exportedNonNullableGodotTypes is { Count: > 0 })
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

            if (isInnerClass)
            {
                var containingType = symbol.ContainingType;

                while (containingType != null)
                {
                    source.Append("}\n"); // outer class

                    containingType = containingType.ContainingType;
                }
            }

            if (hasNamespace)
            {
                source.Append("\n}\n");
            }

            if (needsExportValidationHelper)
            {
                AppendGeneratedExportValidationHelper(source);
            }

            context.AddSource(uniqueHint, SourceText.From(source.ToString(), Encoding.UTF8));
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

            if (methodInfo.Arguments is { Count: > 0 })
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

        private static MethodInfo DetermineMethodInfo(GodotMethodData method)
        {
            PropertyInfo returnVal;

            if (method.RetType != null)
            {
                returnVal = DeterminePropertyInfo(method.RetType.Value.MarshalType,
                    method.RetType.Value.TypeSymbol,
                    name: string.Empty);
            }
            else
            {
                returnVal = new PropertyInfo(VariantType.Nil, string.Empty, PropertyHint.None,
                    hintString: null, PropertyUsageFlags.Default, exported: false);
            }

            int paramCount = method.ParamTypes.Length;

            List<PropertyInfo>? arguments;

            if (paramCount > 0)
            {
                arguments = new(capacity: paramCount);

                for (int i = 0; i < paramCount; i++)
                {
                    arguments.Add(DeterminePropertyInfo(method.ParamTypes[i],
                        method.Method.Parameters[i].Type,
                        name: method.Method.Parameters[i].Name));
                }
            }
            else
            {
                arguments = null;
            }

            MethodFlags flags = MethodFlags.Default;

            if (method.Method.IsStatic)
            {
                flags |= MethodFlags.Static;
            }

            return new MethodInfo(method.Method.Name, returnVal, flags, arguments,
                defaultArguments: null);
        }

        private static PropertyInfo DeterminePropertyInfo(MarshalType marshalType, ITypeSymbol typeSymbol, string name)
        {
            var memberVariantType = MarshalUtils.ConvertMarshalTypeToVariantType(marshalType)!.Value;

            var propUsage = PropertyUsageFlags.Default;

            if (memberVariantType == VariantType.Nil)
                propUsage |= PropertyUsageFlags.NilIsVariant;

            string? className = null;
            if (memberVariantType == VariantType.Object && typeSymbol is INamedTypeSymbol namedTypeSymbol)
            {
                className = namedTypeSymbol.GetPropertyInfoClassName();
            }

            return new PropertyInfo(memberVariantType, name,
                PropertyHint.None, string.Empty, propUsage, className, exported: false);
        }

        private static void AppendMethodTrampoline(StringBuilder source, GodotMethodData method)
        {
            string methodName = method.Method.Name;
            int parameterCount = method.ParamTypes.Length;
            bool isStatic = method.Method.IsStatic;

            source.Append("            var aux_delegate_")
                .Append(parameterCount).Append("_").Append(methodName)
                .Append(" = ")
                .Append("trampoline_")
                .Append(parameterCount).Append("_").Append(methodName)
                .Append(";\n");

            DoAppendTrampoline(source, methodName, parameterCount, isStatic);

            if (method.Method is { IsOverride: true, OverriddenMethod: not null } &&
                method.Method.OverriddenMethod.ContainingType
                    .ContainingAssembly is { Name: "GodotSharp" or "GodotSharpEditor" })
            {
                // Only do this for native virtual methods by checking that it is also in MethodName.
                if (method.Method.OverriddenMethod.ContainingType.GetTypeMembers()
                        .FirstOrDefault(s => s.Name == "MethodName")?
                        .MemberNames.Any(name => name == method.Method.Name) ?? false)
                {
                    INamedTypeSymbol overriddenContainingType =
                        method.Method.OverriddenMethod.ContainingType;

                    DoAppendTrampoline(source, methodName, parameterCount, isStatic, overriddenContainingType);
                }
            }

            static void DoAppendTrampoline(StringBuilder source,
                string methodName, int parameterCount,
                bool isStatic, INamedTypeSymbol? overriddenContainingType = null)
            {
                source.Append("            collector.TryAdd(new(");

                if (overriddenContainingType != null)
                    source.Append(overriddenContainingType.FullQualifiedNameIncludeGlobal()).Append(".");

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
            List<(string Name, ITypeSymbol Type)> exportedNonNullableGodotTypes
        )
        {
            bool needsExportValidationHelper = false;

            foreach (var (memberName, memberType) in exportedNonNullableGodotTypes)
            {
                // Check if this is a string type
                bool isString = memberType.SpecialType == SpecialType.System_String;

                // Check if this is a StringName type
                bool isStringName = MarshalUtils.IsStringNameType(memberType);

                // Check if this is a packed array type
                bool isPackedArray = MarshalUtils.IsPackedArrayType(memberType);

                source.Append("        ");

                if (isString)
                {
                    // For string, initialize with string.Empty instead of throwing
                    source.Append($"this.{memberName} ??= string.Empty;\n");
                }
                else if (isStringName)
                {
                    // For StringName, initialize with new StringName() instead of throwing
                    source.Append($"this.{memberName} ??= new global::Godot.StringName();\n");
                }
                else if (isPackedArray)
                {
                    // For packed arrays, initialize with Array.Empty instead of throwing
                    source.Append($"this.{memberName} ??= global::System.Array.Empty<");

                    var arrayType = (IArrayTypeSymbol)memberType;
                    source.Append(arrayType.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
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
            INamedTypeSymbol classSymbol,
            GodotMethodData method,
            StringBuilder source
        )
        {
            string methodName = method.Method.Name;
            int parameterCount = method.ParamTypes.Length;

            INamedTypeSymbol castClassSymbol = classSymbol;

            // To match the behavior of InvokeGodotClassMethod, native virtual methods must
            // be invoked on a variable of the method declaring type, not the overriding type.
            // e.g.: '((Node)obj)._EnterTree' vs '((DerivedScriptClass)obj)._EnterTree'.
            // These two will behave differently if the derived class hides the method
            // (with the 'new' keyword) instead of overriding it.
            if (method.Method is { IsOverride: true, OverriddenMethod: not null } &&
                method.Method.OverriddenMethod.ContainingType
                    .ContainingAssembly is { Name: "GodotSharp" or "GodotSharpEditor" })
            {
                // Only do this for native virtual methods by checking that it is also in MethodName.
                // This is not only for correctness, but to also avoid issues with protected functions like Dispose(bool).
                if (method.Method.OverriddenMethod.ContainingType.GetTypeMembers()
                        .FirstOrDefault(s => s.Name == "MethodName")?
                        .MemberNames.Any(name => name == method.Method.Name) ?? false)
                {
                    castClassSymbol = method.Method.OverriddenMethod.ContainingType;
                }
            }

            bool isStaticMethod = method.Method.IsStatic;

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

            if (method.RetType != null)
                source.Append("                var callRet = ");
            else
                source.Append("                ");

            if (!isStaticMethod)
                source.Append("((").Append(castClassSymbol.FullQualifiedNameIncludeGlobal()).Append(")godotObject).");
            source.Append("@");
            source.Append(methodName);
            source.Append("(");

            for (int i = 0; i < method.ParamTypes.Length; i++)
            {
                if (i != 0)
                    source.Append(", ");

                source.AppendNativeVariantToManagedExpr(("args[", i, "]"),
                    method.ParamTypeSymbols[i], method.ParamTypes[i]);
            }

            source.Append(");\n");

            if (method.RetType != null)
            {
                source.Append("                return ");
                source.AppendManagedToNativeVariantExpr("callRet",
                    method.RetType.Value.TypeSymbol, method.RetType.Value.MarshalType);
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
