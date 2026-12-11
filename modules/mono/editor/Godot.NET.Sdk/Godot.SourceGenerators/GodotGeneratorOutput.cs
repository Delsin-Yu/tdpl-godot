using System;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Godot.SourceGenerators
{
    /// <summary>
    /// The output of a source generator. Abstracted so the generators can be driven both by the
    /// incremental pipeline (<see cref="SourceProductionContext"/>) and by a legacy
    /// <see cref="ISourceGenerator"/> execution (<see cref="GeneratorExecutionContext"/>), running
    /// the exact same code.
    /// </summary>
    internal interface IGodotGeneratorOutput
    {
        void AddSource(string hintName, SourceText sourceText);
        void ReportDiagnostic(Diagnostic diagnostic);
    }

    internal readonly struct IncrementalGeneratorOutput : IGodotGeneratorOutput
    {
        private readonly SourceProductionContext _context;

        public IncrementalGeneratorOutput(SourceProductionContext context)
        {
            _context = context;
        }

        public void AddSource(string hintName, SourceText sourceText)
            => _context.AddSource(hintName, sourceText);

        public void ReportDiagnostic(Diagnostic diagnostic)
            => _context.ReportDiagnostic(diagnostic);
    }

    internal readonly struct LegacyGeneratorOutput : IGodotGeneratorOutput
    {
        private readonly GeneratorExecutionContext _context;

        public LegacyGeneratorOutput(GeneratorExecutionContext context)
        {
            _context = context;
        }

        public void AddSource(string hintName, SourceText sourceText)
            => _context.AddSource(hintName, sourceText);

        public void ReportDiagnostic(Diagnostic diagnostic)
            => _context.ReportDiagnostic(diagnostic);
    }

    /// <summary>
    /// The analyzer config options the Godot source generators read, abstracted so they can be
    /// read both from the incremental pipeline and from a legacy execution.
    /// </summary>
    internal interface IGodotGeneratorOptions
    {
        bool TryGetGlobalAnalyzerProperty(string property, out string? value);
    }

    internal readonly struct AnalyzerConfigOptionsProviderSource : IGodotGeneratorOptions
    {
        private readonly AnalyzerConfigOptionsProvider _optionsProvider;

        public AnalyzerConfigOptionsProviderSource(AnalyzerConfigOptionsProvider optionsProvider)
        {
            _optionsProvider = optionsProvider;
        }

        public bool TryGetGlobalAnalyzerProperty(string property, out string? value)
            => _optionsProvider.TryGetGlobalAnalyzerProperty(property, out value);
    }

    internal readonly struct GeneratorExecutionContextOptions : IGodotGeneratorOptions
    {
        private readonly GeneratorExecutionContext _context;

        public GeneratorExecutionContextOptions(GeneratorExecutionContext context)
        {
            _context = context;
        }

        public bool TryGetGlobalAnalyzerProperty(string property, out string? value)
            => _context.TryGetGlobalAnalyzerProperty(property, out value);
    }

    internal static class GodotGeneratorOptionsExtensions
    {
        public static bool AreGodotSourceGeneratorsDisabled(this IGodotGeneratorOptions options)
            => options.TryGetGlobalAnalyzerProperty("GodotSourceGenerators", out string? toggle) &&
               toggle != null &&
               toggle.Equals("disabled", StringComparison.OrdinalIgnoreCase);

        public static bool IsGodotSourceGeneratorDisabled(this IGodotGeneratorOptions options, string generatorName) =>
            options.AreGodotSourceGeneratorsDisabled() ||
            (options.TryGetGlobalAnalyzerProperty("GodotDisabledSourceGenerators", out string? disabledGenerators) &&
             disabledGenerators != null &&
             disabledGenerators.Split(';').Contains(generatorName));

        public static bool IsGodotToolsProject(this IGodotGeneratorOptions options)
            => options.TryGetGlobalAnalyzerProperty("IsGodotToolsProject", out string? toggle) &&
               toggle != null &&
               toggle.Equals("true", StringComparison.OrdinalIgnoreCase);

        public static bool IsGodotEnableExportNullChecks(this IGodotGeneratorOptions options)
            => options.TryGetGlobalAnalyzerProperty("GodotEnableExportNullChecks", out string? toggle) &&
               toggle != null &&
               toggle.Equals("true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Reads the <c>GodotProjectDir</c> property, which can be base64 encoded as a workaround
        /// for https://github.com/dotnet/roslyn/issues/51692.
        /// </summary>
        public static string GetGodotProjectDir(this IGodotGeneratorOptions options)
        {
            // NOTE: NotNullWhen diagnostics don't work on projects targeting .NET Standard 2.0
            // ReSharper disable once ReplaceWithStringIsNullOrEmpty
            if (!options.TryGetGlobalAnalyzerProperty("GodotProjectDirBase64", out string? godotProjectDir) ||
                godotProjectDir!.Length == 0)
            {
                if (!options.TryGetGlobalAnalyzerProperty("GodotProjectDir", out godotProjectDir) ||
                    godotProjectDir!.Length == 0)
                {
                    throw new InvalidOperationException("Property 'GodotProjectDir' is null or empty.");
                }

                return godotProjectDir;
            }

            // Workaround for https://github.com/dotnet/roslyn/issues/51692
            return Encoding.UTF8.GetString(Convert.FromBase64String(godotProjectDir));
        }

        /// <summary>
        /// Reports the diagnostics a generator collected while analyzing a class.
        /// </summary>
        public static void ReportDiagnostics(this IGodotGeneratorOutput output,
            GodotScriptClassInfo classInfo, GodotGeneratorKind generator)
        {
            foreach (var diagnostic in classInfo.Diagnostics)
            {
                if (diagnostic.Generator == generator)
                    output.ReportDiagnostic(diagnostic.ToDiagnostic());
            }
        }
    }
}
