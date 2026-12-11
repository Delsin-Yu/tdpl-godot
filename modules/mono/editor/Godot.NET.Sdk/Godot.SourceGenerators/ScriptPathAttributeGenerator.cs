using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    [Generator]
    public class ScriptPathAttributeGenerator : IIncrementalGenerator, ISourceGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var godotClasses = GodotScriptClassProvider.CreateProvider(context).Collect();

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

            Generate(output,
                GodotScriptClassProvider.CreateClassInfos(context.Compilation, context.CancellationToken)
                    .ToImmutableArray(),
                options);
        }

        /// <summary>
        /// A class that gets a <c>[ScriptPath]</c> attribute, with the declarations of the class that
        /// are in a file that matches the class name.
        /// </summary>
        private sealed class GodotScriptClassEntry
        {
            public GodotScriptClassEntry(GodotScriptClassInfo classInfo,
                ImmutableArray<GodotScriptDeclarationInfo> declarations)
            {
                ClassInfo = classInfo;
                Declarations = declarations;
            }

            public GodotScriptClassInfo ClassInfo { get; }
            public ImmutableArray<GodotScriptDeclarationInfo> Declarations { get; }
        }

        private static void Generate(
            IGodotGeneratorOutput output,
            ImmutableArray<GodotScriptClassInfo> godotClasses,
            IGodotGeneratorOptions options
        )
        {
            if (options.IsGodotSourceGeneratorDisabled("ScriptPathAttribute"))
                return;

            if (options.IsGodotToolsProject())
                return;

            string godotProjectDir = options.GetGodotProjectDir();

            var scriptClasses = new List<GodotScriptClassEntry>();

            foreach (var classInfo in godotClasses)
            {
                if (classInfo.Declarations.Length == 0)
                    continue;

                // Ignore inner classes, non-partial classes and classes whose name is not the same
                // as the file name.
                var declarations = ImmutableArray.CreateBuilder<GodotScriptDeclarationInfo>();

                foreach (var declaration in classInfo.Declarations)
                {
                    if (declaration.IsNested)
                        continue;

                    if (!declaration.IsPartial)
                        continue;

                    if (Path.GetFileNameWithoutExtension(declaration.FilePath) != classInfo.SimpleName)
                        continue;

                    declarations.Add(declaration);
                }

                if (declarations.Count > 0)
                    scriptClasses.Add(new GodotScriptClassEntry(classInfo, declarations.ToImmutable()));
            }

            var usedPaths = new HashSet<string>();

            foreach (var godotClass in scriptClasses)
            {
                VisitGodotScriptClass(output, godotProjectDir, usedPaths, godotClass);
            }

            if (scriptClasses.Count <= 0)
                return;

            AddScriptTypesAssemblyAttr(output, scriptClasses);
        }

        private static void VisitGodotScriptClass(
            IGodotGeneratorOutput output,
            string godotProjectDir,
            HashSet<string> usedPaths,
            GodotScriptClassEntry godotClass
        )
        {
            var classInfo = godotClass.ClassInfo;
            var attributes = new StringBuilder();

            // Remember files for which we already added an attribute, to prevent unnecessary duplicates.
            var attributedFiles = new List<string>();

            foreach (var declaration in godotClass.Declarations)
            {
                if (attributedFiles.Contains(declaration.FilePath))
                    continue;

                attributedFiles.Add(declaration.FilePath);

                if (attributes.Length != 0)
                    attributes.Append("\n");

                string scriptPath = RelativeToDir(declaration.FilePath, godotProjectDir);
                if (!usedPaths.Add(scriptPath))
                {
                    output.ReportDiagnostic(Diagnostic.Create(
                        Common.MultipleClassesInGodotScriptRule,
                        declaration.IdentifierLocation,
                        classInfo.SimpleName
                    ));
                    return;
                }

                attributes.Append(@"[ScriptPathAttribute(""res://");
                attributes.Append(scriptPath);
                attributes.Append(@""")]");
            }

            string classNs = classInfo.ClassNamespace;
            bool hasNamespace = classInfo.HasNamespace;

            string uniqueHint = classInfo.HintNameBase + "_ScriptPath.generated";

            var source = new StringBuilder();

            // using Godot;
            // namespace {classNs} {
            //     {attributesBuilder}
            //     partial class {className} { }
            // }

            source.Append("using Godot;\n");

            if (hasNamespace)
            {
                source.Append("namespace ");
                source.Append(classNs);
                source.Append(" {\n\n");
            }

            source.Append(attributes);
            source.Append("\npartial class ");
            source.Append(classInfo.MinimalQualifiedName);
            source.Append("\n{\n}\n");

            if (hasNamespace)
            {
                source.Append("\n}\n");
            }

            output.AddSource(uniqueHint, SourceText.From(source.ToString(), Encoding.UTF8));
        }

        private static void AddScriptTypesAssemblyAttr(IGodotGeneratorOutput output,
            List<GodotScriptClassEntry> godotClasses)
        {
            var sourceBuilder = new StringBuilder();

            sourceBuilder.Append("[assembly:");
            sourceBuilder.Append(GodotClasses.AssemblyHasScriptsAttr);
            sourceBuilder.Append("(new System.Type[] {");

            bool first = true;

            foreach (var godotClass in godotClasses)
            {
                var classInfo = godotClass.ClassInfo;

                if (!first)
                    sourceBuilder.Append(", ");
                first = false;
                sourceBuilder.Append("typeof(");
                sourceBuilder.Append(classInfo.AssemblyAttrTypeName);
                if (classInfo.IsGenericType)
                    sourceBuilder.Append($"<{new string(',', classInfo.TypeParameterCount - 1)}>");
                sourceBuilder.Append(")");
            }

            sourceBuilder.Append("})]\n");

            output.AddSource("AssemblyScriptTypes.generated",
                SourceText.From(sourceBuilder.ToString(), Encoding.UTF8));
        }

        private static string RelativeToDir(string path, string dir)
        {
            // Make sure the directory ends with a path separator
            dir = Path.Combine(dir, " ").TrimEnd();

            if (Path.DirectorySeparatorChar == '\\')
                dir = dir.Replace("/", "\\") + "\\";

            var fullPath = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            var relRoot = new Uri(Path.GetFullPath(dir), UriKind.Absolute);

            // MakeRelativeUri converts spaces to %20, hence why we need UnescapeDataString
            return Uri.UnescapeDataString(relRoot.MakeRelativeUri(fullPath).ToString());
        }
    }
}
