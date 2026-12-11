using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptSignalsGenerator : IIncrementalGenerator, ISourceGenerator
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

        internal static string SignalDelegateSuffix = "EventHandler";

        private static void Generate(
            IGodotGeneratorOutput output,
            GodotScriptClassInfo classInfo,
            IGodotGeneratorOptions options
        )
        {
            if (options.IsGodotSourceGeneratorDisabled("ScriptSignals"))
                return;

            output.ReportDiagnostics(classInfo, GodotGeneratorKind.ScriptSignals);

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            string uniqueHint = classInfo.HintNameBase + "_ScriptSignals.generated";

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

            var godotSignalDelegates = new List<GodotScriptSignalData>();

            foreach (var signalDelegate in classInfo.Signals)
            {
                if (signalDelegate.HasInvokeData)
                    godotSignalDelegates.Add(signalDelegate);
            }

            source.Append("#pragma warning disable CS0109 // Disable warning about redundant 'new' keyword\n");

            source.Append("    /// <summary>\n")
                .Append("    /// Cached StringNames for the signals contained in this class, for fast lookup.\n")
                .Append("    /// </summary>\n");

            source.Append("    public new class SignalName : ")
                .Append(classInfo.BaseTypeFullName)
                .Append(".SignalName {\n");

            // Generate cached StringNames for methods and properties, for fast lookup

            foreach (var signalDelegate in godotSignalDelegates)
            {
                string signalName = signalDelegate.Name!;

                source.Append("        /// <summary>\n")
                    .Append("        /// Cached name for the '")
                    .Append(signalName)
                    .Append("' signal.\n")
                    .Append("        /// </summary>\n");

                source.Append("        public new static readonly global::Godot.StringName @");
                source.Append(signalName);
                source.Append(" = \"");
                source.Append(signalName);
                source.Append("\";\n");
            }

            source.Append("    }\n"); // end of class SignalName

            // Generate GetGodotSignalList

            if (godotSignalDelegates.Count > 0)
            {
                const string ListType = "global::System.Collections.Generic.List<global::Godot.Bridge.MethodInfo>";

                source.Append("    /// <summary>\n")
                    .Append("    /// Get the signal information for all the signals declared in this class.\n")
                    .Append("    /// This method is used by Godot to register the available signals in the editor.\n")
                    .Append("    /// Do not call this method.\n")
                    .Append("    /// </summary>\n");

                source.Append(
                    "    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]\n");

                source.Append("    internal new static ")
                    .Append(ListType)
                    .Append(" GetGodotSignalList()\n    {\n");

                source.Append("        var signals = new ")
                    .Append(ListType)
                    .Append("(")
                    .Append(godotSignalDelegates.Count)
                    .Append(");\n");

                foreach (var signalDelegateData in godotSignalDelegates)
                {
                    AppendMethodInfo(source, signalDelegateData.Info);
                }

                source.Append("        return signals;\n");
                source.Append("    }\n");
            }

            // Generate GetGodotRaiseSignalTrampolines

            {
                source.Append("    ").Append(classInfo.IsSealed ? "" : "protected ")
                    .Append("internal new static partial class GodotInternal\n    {\n");

                const string CollectorType = "global::Godot.Bridge.RaiseSignalTrampolineCollector";

                source.Append("        public static void GetGodotRaiseSignalTrampolines(")
                    .Append(CollectorType).Append(" collector)\n        {\n");

                foreach (var signal in godotSignalDelegates)
                {
                    GenerateRaiseSignalTrampoline(classInfo, signal, source);
                    AppendRaiseSignalTrampoline(source, signal);
                }

                source.Append("        }\n");

                source.Append("    }\n"); // partial class GodotInternal
            }

            source.Append("#pragma warning restore CS0109\n");

            // Generate signal event

            foreach (var signalDelegate in godotSignalDelegates)
            {
                string signalName = signalDelegate.Name!;

                // TODO: Hide backing event from code-completion and debugger
                // The reason we have a backing field is to hide the invoke method from the event,
                // as it doesn't emit the signal, only the event delegates. This can confuse users.
                // Maybe we should directly connect the delegates, as we do with native signals?
                source.Append("    private ")
                    .Append(signalDelegate.DelegateFullName)
                    .Append(" backing_")
                    .Append(signalName)
                    .Append(";\n");

                source.Append(
                    $"    /// <inheritdoc cref=\"{signalDelegate.DelegateFullName}\"/>\n");

                source.Append($"    {signalDelegate.AccessibilityKeyword} event ")
                    .Append(signalDelegate.DelegateFullName)
                    .Append(" @")
                    .Append(signalName)
                    .Append(" {\n")
                    .Append("        add => backing_")
                    .Append(signalName)
                    .Append(" += value;\n")
                    .Append("        remove => backing_")
                    .Append(signalName)
                    .Append(" -= value;\n")
                    .Append("    }\n");

                // Generate EmitSignal{EventName} method to raise the event

                var parameters = signalDelegate.Parameters;
                int paramCount = parameters.Length;

                string raiseMethodModifiers =
                    signalDelegate.IsClassSealed ? "private" : "protected";

                source.Append($"    {raiseMethodModifiers} void EmitSignal{signalName}(");
                for (int i = 0; i < paramCount; i++)
                {
                    var paramData = parameters[i];
                    source.Append($"{paramData.Type.FullName} @{paramData.Name}");
                    if (i < paramCount - 1)
                    {
                        source.Append(", ");
                    }
                }

                source.Append(")\n");
                source.Append("    {\n");
                source.Append($"        EmitSignal(SignalName.{signalName}, [");
                for (int i = 0; i < paramCount; i++)
                {
                    var paramData = parameters[i];

                    if (i != 0)
                    {
                        source.Append(", ");
                    }

                    // Enums must be converted to the underlying type before they can be implicitly converted to Variant
                    if (paramData.Type.IsEnum)
                    {
                        source.Append($"({paramData.Type.EnumUnderlyingFullName})@{paramData.Name}");
                        continue;
                    }

                    source.Append($"@{paramData.Name}");
                }

                source.Append("]);\n");
                source.Append("    }\n");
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

        private static void AppendMethodInfo(StringBuilder source, MethodInfo methodInfo)
        {
            source.Append("        signals.Add(new(name: SignalName.@")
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

        private static void AppendRaiseSignalTrampoline(StringBuilder source, GodotScriptSignalData signal)
        {
            string signalName = signal.Name!;
            int parameterCount = signal.ParameterCount;

            source.Append("            var aux_delegate_")
                .Append(parameterCount).Append("_").Append(signalName)
                .Append(" = ")
                .Append("trampoline_")
                .Append(parameterCount).Append("_").Append(signalName)
                .Append(";\n");

            source.Append("            collector.TryAdd(new(SignalName.@")
                .Append(signalName).Append(", ").Append(parameterCount)
                .Append("), new(");

            source
                .Append("aux_delegate_")
                .Append(parameterCount).Append("_").Append(signalName)
                .Append(".Method.MethodHandle.GetFunctionPointer()");

            source.Append("));\n");
        }

        private static void GenerateRaiseSignalTrampoline(
            GodotScriptClassInfo classInfo,
            GodotScriptSignalData signal,
            StringBuilder source
        )
        {
            string signalName = signal.Name!;
            var parameters = signal.Parameters;
            int parameterCount = parameters.Length;

            source
                .Append("            static void trampoline_")
                .Append(parameterCount).Append("_").Append(signalName)
                .Append("(object godotObject, NativeVariantPtrArgs args, ")
                .Append("ref godot_variant_call_error callError)\n            {\n");

            source.Append("                if (args.Count != ");
            source.Append(parameterCount);
            source.Append(") {\n");
            source.Append("                    callError = ")
                .Append("godot_variant_call_error.CreateInvalidArgumentCountError(expected: ")
                .Append(parameterCount).Append(", provided: args.Count);\n");
            source.Append("                    return;\n");
            source.Append("                }\n");

            source
                .Append("                ((").Append(classInfo.FullyQualifiedNameIncludeGlobal)
                .Append(")godotObject).backing_")
                .Append(signalName)
                .Append("?.Invoke(");

            for (int i = 0; i < parameters.Length; i++)
            {
                if (i != 0)
                    source.Append(", ");

                source.AppendNativeVariantToManagedExpr(("args[", i, "]"),
                    parameters[i].Type, parameters[i].MarshalType);
            }

            source.Append(");\n");

            source.Append("            }\n");
        }
    }
}
