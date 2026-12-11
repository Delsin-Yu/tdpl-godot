using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Godot.SourceGenerators
{
    /// <summary>
    /// The single syntax provider shared by every Godot source generator.
    /// </summary>
    /// <remarks>
    /// The transform extracts everything the generators need from the semantic model into
    /// <see cref="GodotScriptClassInfo"/>, a value snapshot of the class for which equality is
    /// implemented. Neither the compilation, nor the semantic model, nor any symbol ends up in
    /// the pipeline, so an unchanged class doesn't invalidate the generated sources.
    /// </remarks>
    internal static class GodotScriptClassProvider
    {
        /// <summary>
        /// Creates the provider that yields one <see cref="GodotScriptClassInfo"/> per Godot script
        /// class, in syntax declaration order (same order as the old whole-compilation walk).
        /// </summary>
        public static IncrementalValuesProvider<GodotScriptClassInfo> CreateProvider(
            IncrementalGeneratorInitializationContext context)
        {
            return context.SyntaxProvider
                .CreateSyntaxProvider(
                    static (node, _) => node is ClassDeclarationSyntax classDeclaration &&
                                        classDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword),
                    static (syntaxContext, cancellationToken) =>
                        TryCreateClassInfo(syntaxContext, cancellationToken))
                .Where(static classInfo => classInfo is not null)
                .Select(static (classInfo, _) => classInfo!);
        }

        /// <summary>
        /// Yields the same class infos as the incremental provider, in the same order, for the
        /// legacy <see cref="ISourceGenerator"/> execution path.
        /// </summary>
        public static IEnumerable<GodotScriptClassInfo> CreateClassInfos(
            Compilation compilation,
            CancellationToken cancellationToken)
        {
            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                var semanticModel = compilation.GetSemanticModel(syntaxTree);

                foreach (var classDeclarationSyntax in syntaxTree.GetRoot(cancellationToken)
                             .DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (!classDeclarationSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
                        continue;

                    var classInfo = TryCreateClassInfo(classDeclarationSyntax, semanticModel, cancellationToken);

                    if (classInfo != null)
                        yield return classInfo;
                }
            }
        }

        private static GodotScriptClassInfo? TryCreateClassInfo(
            GeneratorSyntaxContext context,
            CancellationToken cancellationToken)
            => TryCreateClassInfo((ClassDeclarationSyntax)context.Node, context.SemanticModel, cancellationToken);

        private static GodotScriptClassInfo? TryCreateClassInfo(
            ClassDeclarationSyntax classDeclarationSyntax,
            SemanticModel semanticModel,
            CancellationToken cancellationToken)
        {
            if (semanticModel.GetDeclaredSymbol(classDeclarationSyntax, cancellationToken)
                is not { BaseType: not null } symbol)
            {
                return null;
            }

            if (!symbol.BaseType.InheritsFrom("GodotSharp", GodotClasses.GodotObject))
                return null;

            // Gather every declaration of the class, and remember the first one the generators
            // would have visited (that's the one that produces the model, so each class is
            // yielded exactly once, at its first declaration).
            var declarations = ImmutableArray.CreateBuilder<GodotScriptDeclarationInfo>();
            ClassDeclarationSyntax? primaryDeclaration = null;

            foreach (var syntaxReference in symbol.DeclaringSyntaxReferences)
            {
                if (syntaxReference.GetSyntax(cancellationToken) is not ClassDeclarationSyntax declaration)
                    continue;

                bool isPartial = declaration.IsPartial();
                bool isNested = declaration.IsNested();

                // Report and skip non-partial classes, and nested classes in non-partial types.
                bool areAllOuterTypesPartial = !isNested || declaration.AreAllOuterTypesPartial(out _);

                declarations.Add(new GodotScriptDeclarationInfo(
                    declaration.SyntaxTree.FilePath,
                    declaration.Identifier.GetLocation(),
                    isPartial,
                    isNested,
                    areAllOuterTypesPartial));

                if (primaryDeclaration == null && isPartial && areAllOuterTypesPartial)
                    primaryDeclaration = declaration;
            }

            if (primaryDeclaration == null ||
                primaryDeclaration.SyntaxTree != classDeclarationSyntax.SyntaxTree ||
                primaryDeclaration.SpanStart != classDeclarationSyntax.SpanStart)
            {
                return null;
            }

            return CreateClassInfo(semanticModel, symbol, declarations.ToImmutable(), cancellationToken);
        }

        private static GodotScriptClassInfo CreateClassInfo(
            SemanticModel semanticModel,
            INamedTypeSymbol symbol,
            ImmutableArray<GodotScriptDeclarationInfo> declarations,
            CancellationToken cancellationToken)
        {
            var compilation = semanticModel.Compilation;
            var typeCache = new MarshalUtils.TypeCache(compilation);
            var diagnostics = ImmutableArray.CreateBuilder<GodotScriptDiagnostic>();

            var containingTypes = ImmutableArray.CreateBuilder<GodotScriptContainingType>();
            {
                List<GodotScriptContainingType> stack = new();

                for (var containingType = symbol.ContainingType;
                     containingType != null;
                     containingType = containingType.ContainingType)
                {
                    stack.Add(new GodotScriptContainingType(
                        containingType.GetDeclarationKeyword(),
                        containingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }

                stack.Reverse(); // Outermost first, the order the generated code opens the types.
                containingTypes.AddRange(stack);
            }

            string classNamespace = symbol.ContainingNamespace is { IsGlobalNamespace: false } namespaceSymbol
                ? namespaceSymbol.FullQualifiedNameOmitGlobal()
                : string.Empty;

            var allMembers = symbol.GetMembers();

            var propertySymbols = allMembers
                .Where(s => s.Kind == SymbolKind.Property)
                .Cast<IPropertySymbol>()
                .ToArray();

            var fieldSymbols = allMembers
                .Where(s => s is { Kind: SymbolKind.Field, IsImplicitlyDeclared: false })
                .Cast<IFieldSymbol>()
                .ToArray();

            var methods = CreateMethods(symbol, typeCache);
            var nullCheckMembers = CreateNullCheckMembers(propertySymbols, fieldSymbols, compilation);
            var signals = CreateSignals(symbol, typeCache, diagnostics);
            var (properties, fields) = CreateMembers(propertySymbols, fieldSymbols, compilation, typeCache,
                symbol.IsToolClass(), symbol.InheritsFrom("GodotSharp", GodotClasses.Node), diagnostics);

            return new GodotScriptClassInfo(
                simpleName: symbol.Name,
                hintNameBase: symbol.FullQualifiedNameOmitGlobal().SanitizeQualifiedNameForUniqueHint(),
                classNamespace: classNamespace,
                minimalQualifiedName: symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                fullyQualifiedNameIncludeGlobal: symbol.FullQualifiedNameIncludeGlobal(),
                baseTypeFullName: symbol.BaseType!.FullQualifiedNameIncludeGlobal(),
                isSealed: symbol.IsSealed,
                isGenericType: symbol.IsGenericType,
                typeParameterCount: symbol.TypeParameters.Length,
                assemblyAttrTypeName: symbol.ToDisplayString(
                    NullableFlowState.NotNull, SymbolDisplayFormat.FullyQualifiedFormat
                        .WithGenericsOptions(SymbolDisplayGenericsOptions.None)),
                isNode: symbol.InheritsFrom("GodotSharp", GodotClasses.Node),
                isToolClass: symbol.IsToolClass(),
                trampolineBaseTypeFullName: symbol
                    .GetClosestBaseTypeDeclaringGodotInternalMethod("GetGodotClassTrampolines")?
                    .FullQualifiedNameIncludeGlobal(),
                containingTypes: containingTypes.ToImmutable(),
                declarations: declarations,
                methods: methods,
                properties: properties,
                fields: fields,
                signals: signals,
                nullCheckMembers: nullCheckMembers,
                diagnostics: diagnostics.ToImmutable());
        }

        private static bool IsToolClass(this INamedTypeSymbol symbol)
            => symbol.GetAttributes().Any(a => a.AttributeClass?.IsGodotToolAttribute() ?? false);

        private static bool HasIgnoreMemberAttribute(ISymbol member)
            => member.GetAttributes().Any(a => a.AttributeClass?.IsGodotIgnoreMemberAttribute() ?? false);

        #region Methods

        private sealed class MethodOverloadEqualityComparer : IEqualityComparer<GodotMethodData>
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

        private static ImmutableArray<GodotScriptMethodData> CreateMethods(
            INamedTypeSymbol symbol,
            MarshalUtils.TypeCache typeCache)
        {
            var methodSymbols = symbol.GetMembers()
                .Where(s => s.Kind == SymbolKind.Method && !s.IsImplicitlyDeclared)
                .Cast<IMethodSymbol>()
                .Where(m => !m.GetAttributes()
                    .Any(a => a.AttributeClass?.IsGodotIgnoreMemberAttribute() ?? false))
                .Where(m => m.MethodKind == MethodKind.Ordinary);

            var godotClassMethods = methodSymbols.WhereHasGodotCompatibleSignature(typeCache)
                .Distinct(new MethodOverloadEqualityComparer())
                .ToArray();

            if (godotClassMethods.Length == 0)
                return ImmutableArray<GodotScriptMethodData>.Empty;

            var methods = ImmutableArray.CreateBuilder<GodotScriptMethodData>(godotClassMethods.Length);

            foreach (var method in godotClassMethods)
            {
                var parameters = ImmutableArray.CreateBuilder<GodotScriptParameter>(method.ParamTypes.Length);
                var parameterInfos = ImmutableArray.CreateBuilder<PropertyInfo>(method.ParamTypes.Length);

                for (int i = 0; i < method.ParamTypes.Length; i++)
                {
                    var parameter = method.Method.Parameters[i];
                    parameters.Add(new GodotScriptParameter(parameter.Name,
                        GodotScriptTypeRef.Create(method.ParamTypeSymbols[i]), method.ParamTypes[i]));
                    parameterInfos.Add(DeterminePropertyInfo(method.ParamTypes[i],
                        method.ParamTypeSymbols[i], parameter.Name));
                }

                bool hasReturn = method.RetType != null;
                var returnType = hasReturn
                    ? GodotScriptTypeRef.Create(method.RetType!.Value.TypeSymbol)
                    : default;
                var returnMarshalType = hasReturn ? method.RetType!.Value.MarshalType : default;

                PropertyInfo returnVal = hasReturn
                    ? DeterminePropertyInfo(method.RetType!.Value.MarshalType,
                        method.RetType!.Value.TypeSymbol, name: string.Empty)
                    : new PropertyInfo(VariantType.Nil, string.Empty, PropertyHint.None,
                        hintString: null, PropertyUsageFlags.Default, exported: false);

                var methodInfo = CreateMethodInfo(method.Method.Name, method.Method.IsStatic,
                    parameterInfos.MoveToImmutable(), method.ParamTypes.Length, returnVal);

                string castTypeFullName = symbol.FullQualifiedNameIncludeGlobal();
                string? overriddenTypeFullName = null;

                // To match the behavior of InvokeGodotClassMethod, native virtual methods must
                // be invoked on a variable of the method declaring type, not the overriding type.
                // e.g.: '((Node)obj)._EnterTree' vs '((DerivedScriptClass)obj)._EnterTree'.
                // These two will behave differently if the derived class hides the method
                // (with the 'new' keyword) instead of overriding it.
                if (IsNativeVirtualOverride(method.Method))
                {
                    castTypeFullName = method.Method.OverriddenMethod!.ContainingType
                        .FullQualifiedNameIncludeGlobal();
                    overriddenTypeFullName = castTypeFullName;
                }

                methods.Add(new GodotScriptMethodData(method.Method.Name, method.Method.IsStatic,
                    parameters.MoveToImmutable(), hasReturn, returnType, returnMarshalType, methodInfo,
                    castTypeFullName, overriddenTypeFullName));
            }

            return methods.MoveToImmutable();
        }

        /// <summary>
        /// Whether the method overrides a native virtual method, in which case the native declaring
        /// type is used for the invocation and also gets a trampoline entry.
        /// </summary>
        private static bool IsNativeVirtualOverride(IMethodSymbol method)
        {
            if (method is not { IsOverride: true, OverriddenMethod: not null })
                return false;

            if (method.OverriddenMethod.ContainingType.ContainingAssembly
                is not { Name: "GodotSharp" or "GodotSharpEditor" })
            {
                return false;
            }

            // Only do this for native virtual methods by checking that it is also in MethodName.
            // This is not only for correctness, but to also avoid issues with protected functions
            // like Dispose(bool).
            return method.OverriddenMethod.ContainingType.GetTypeMembers()
                .FirstOrDefault(s => s.Name == "MethodName")?
                .MemberNames.Any(name => name == method.Name) ?? false;
        }

        private static MethodInfo CreateMethodInfo(string name, bool isStatic,
            ImmutableArray<PropertyInfo> arguments, int argumentCount, PropertyInfo returnVal)
        {
            MethodFlags flags = MethodFlags.Default;

            if (isStatic)
                flags |= MethodFlags.Static;

            return new MethodInfo(name, returnVal, flags,
                argumentCount > 0 ? arguments : ImmutableArray<PropertyInfo>.Empty,
                ImmutableArray<string?>.Empty);
        }

        /// <summary>
        /// Property info for a method parameter, return value or signal parameter.
        /// </summary>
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

        #endregion

        #region Export null checks

        private static ImmutableArray<GodotScriptNullCheckMember> CreateNullCheckMembers(
            IPropertySymbol[] propertySymbols,
            IFieldSymbol[] fieldSymbols,
            Compilation compilation)
        {
            var nullCheckMembers = ImmutableArray.CreateBuilder<GodotScriptNullCheckMember>();

            foreach (var property in propertySymbols)
            {
                if (property.IsStatic)
                    continue;

                if (NullableUtils.IsExportedNonNullableGodotType(property, property.Type,
                        syntaxTree => compilation.GetSemanticModel(syntaxTree)))
                {
                    nullCheckMembers.Add(CreateNullCheckMember(property.Name, property.Type));
                }
            }

            foreach (var field in fieldSymbols)
            {
                if (field.IsStatic)
                    continue;

                if (NullableUtils.IsExportedNonNullableGodotType(field, field.Type,
                        syntaxTree => compilation.GetSemanticModel(syntaxTree)))
                {
                    nullCheckMembers.Add(CreateNullCheckMember(field.Name, field.Type));
                }
            }

            return nullCheckMembers.ToImmutable();
        }

        private static GodotScriptNullCheckMember CreateNullCheckMember(string name, ITypeSymbol type)
        {
            bool isString = type.SpecialType == SpecialType.System_String;
            bool isStringName = MarshalUtils.IsStringNameType(type);
            bool isPackedArray = MarshalUtils.IsPackedArrayType(type);

            string? arrayElementFullName = isPackedArray && type is IArrayTypeSymbol arrayType
                ? arrayType.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : null;

            return new GodotScriptNullCheckMember(name, isString, isStringName, isPackedArray,
                arrayElementFullName);
        }

        #endregion

        #region Signals

        private static ImmutableArray<GodotScriptSignalData> CreateSignals(
            INamedTypeSymbol symbol,
            MarshalUtils.TypeCache typeCache,
            ImmutableArray<GodotScriptDiagnostic>.Builder diagnostics)
        {
            var signalDelegateSymbols = symbol.GetMembers()
                .Where(s => s.Kind == SymbolKind.NamedType)
                .Cast<INamedTypeSymbol>()
                .Where(namedTypeSymbol => namedTypeSymbol.TypeKind == TypeKind.Delegate)
                .Where(s => s.GetAttributes()
                    .Any(a => a.AttributeClass?.IsGodotSignalAttribute() ?? false));

            var signals = ImmutableArray.CreateBuilder<GodotScriptSignalData>();

            foreach (var signalDelegateSymbol in signalDelegateSymbols)
            {
                string delegateName = signalDelegateSymbol.Name;
                string delegateFullName = signalDelegateSymbol.FullQualifiedNameIncludeGlobal();
                string accessibilityKeyword = signalDelegateSymbol.GetAccessibilityKeyword();
                bool isClassSealed = symbol.IsSealed;

                if (!delegateName.EndsWith(ScriptSignalsGenerator.SignalDelegateSuffix))
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptSignals,
                        Common.SignalDelegateMissingSuffixRule,
                        signalDelegateSymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                        signalDelegateSymbol.ToDisplayString()));

                    signals.Add(new GodotScriptSignalData(delegateName, name: null, delegateFullName,
                        accessibilityKeyword, isClassSealed, hasInvokeData: false,
                        ImmutableArray<GodotScriptParameter>.Empty, hasReturn: false,
                        returnType: default, returnMarshalType: default, info: default));
                    continue;
                }

                string signalName = delegateName.Substring(0,
                    delegateName.Length - ScriptSignalsGenerator.SignalDelegateSuffix.Length);

                var invokeMethodData = signalDelegateSymbol
                    .DelegateInvokeMethod?.HasGodotCompatibleSignature(typeCache);

                if (invokeMethodData == null)
                {
                    var methodSymbol = signalDelegateSymbol.DelegateInvokeMethod;

                    if (methodSymbol != null)
                    {
                        foreach (var parameter in methodSymbol.Parameters)
                        {
                            if (parameter.RefKind != RefKind.None)
                            {
                                diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptSignals,
                                    Common.SignalParameterTypeNotSupportedRule,
                                    parameter.Locations.FirstLocationWithSourceTreeOrDefault(),
                                    parameter.ToDisplayString()));
                                continue;
                            }

                            var marshalType = MarshalUtils.ConvertManagedTypeToMarshalType(parameter.Type, typeCache);
                            if (marshalType == null)
                            {
                                diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptSignals,
                                    Common.SignalParameterTypeNotSupportedRule,
                                    parameter.Locations.FirstLocationWithSourceTreeOrDefault(),
                                    parameter.ToDisplayString()));
                            }
                        }

                        if (!methodSymbol.ReturnsVoid)
                        {
                            diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptSignals,
                                Common.SignalDelegateSignatureMustReturnVoidRule,
                                signalDelegateSymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                                signalDelegateSymbol.ToDisplayString()));
                        }
                    }

                    signals.Add(new GodotScriptSignalData(delegateName, signalName, delegateFullName,
                        accessibilityKeyword, isClassSealed, hasInvokeData: false,
                        ImmutableArray<GodotScriptParameter>.Empty, hasReturn: false,
                        returnType: default, returnMarshalType: default, info: default));
                    continue;
                }

                var invokeData = invokeMethodData.Value;
                var parameters = ImmutableArray.CreateBuilder<GodotScriptParameter>(invokeData.ParamTypes.Length);
                var parameterInfos = ImmutableArray.CreateBuilder<PropertyInfo>(invokeData.ParamTypes.Length);

                for (int i = 0; i < invokeData.ParamTypes.Length; i++)
                {
                    var parameter = invokeData.Method.Parameters[i];
                    parameters.Add(new GodotScriptParameter(parameter.Name,
                        GodotScriptTypeRef.Create(invokeData.ParamTypeSymbols[i]), invokeData.ParamTypes[i]));
                    parameterInfos.Add(DeterminePropertyInfo(invokeData.ParamTypes[i],
                        invokeData.ParamTypeSymbols[i], parameter.Name));
                }

                bool hasReturn = invokeData.RetType != null;
                var returnType = hasReturn
                    ? GodotScriptTypeRef.Create(invokeData.RetType!.Value.TypeSymbol)
                    : default;
                var returnMarshalType = hasReturn ? invokeData.RetType!.Value.MarshalType : default;

                PropertyInfo returnVal = hasReturn
                    ? DeterminePropertyInfo(invokeData.RetType!.Value.MarshalType,
                        invokeData.RetType!.Value.TypeSymbol, name: string.Empty)
                    : new PropertyInfo(VariantType.Nil, string.Empty, PropertyHint.None,
                        hintString: null, PropertyUsageFlags.Default, exported: false);

                var methodInfo = CreateMethodInfo(signalName, isStatic: false,
                    parameterInfos.MoveToImmutable(), invokeData.ParamTypes.Length, returnVal);

                signals.Add(new GodotScriptSignalData(delegateName, signalName, delegateFullName,
                    accessibilityKeyword, isClassSealed, hasInvokeData: true,
                    parameters.MoveToImmutable(), hasReturn, returnType, returnMarshalType, methodInfo));
            }

            return signals.ToImmutable();
        }

        #endregion

        #region Properties and fields

        private struct MemberEntry
        {
            public ISymbol Member;
            public bool IsField;
            public string Name;
            public bool IsIgnoredMember;
            public bool IsStatic;
            public bool IsIndexer;
            public bool HasExplicitInterfaceImplementation;
            public bool SymbolIsReadOnly;
            public bool SymbolIsWriteOnly;
            public bool HasSetter;
            public bool SetterIsInitOnly;
            public bool IsExport;
            public bool IsExportToolButton;
            public MarshalType? MarshalType;
            public GodotScriptTypeRef Type;
            public bool IsRegistrationMember;
            public bool IsSerializationMember;
            public bool IsDefValMember;
            public bool HasNodeType;
            public string? DefaultValue;
            public ImmutableArray<PropertyInfo> GroupingInfos;
            public PropertyInfo? PropertyInfo;
            public string SourcePath;
            public int SourceStartLine;

            public GodotScriptMemberData ToMemberData()
            {
                return new GodotScriptMemberData(Name, IsIgnoredMember, IsStatic, IsIndexer,
                    HasExplicitInterfaceImplementation, SymbolIsReadOnly, SymbolIsWriteOnly,
                    HasSetter, SetterIsInitOnly, IsExport, IsExportToolButton, MarshalType, Type,
                    IsRegistrationMember, IsSerializationMember, IsDefValMember, HasNodeType,
                    DefaultValue, GroupingInfos, PropertyInfo, SourcePath, SourceStartLine);
            }
        }

        private static (
            ImmutableArray<GodotScriptMemberData> Properties,
            ImmutableArray<GodotScriptMemberData> Fields)
            CreateMembers(
                IPropertySymbol[] propertySymbols,
                IFieldSymbol[] fieldSymbols,
                Compilation compilation,
                MarshalUtils.TypeCache typeCache,
                bool isToolClass,
                bool isNode,
                ImmutableArray<GodotScriptDiagnostic>.Builder diagnostics)
        {
            var properties = new MemberEntry[propertySymbols.Length];
            var fields = new MemberEntry[fieldSymbols.Length];

            for (int i = 0; i < propertySymbols.Length; i++)
                properties[i] = CreateMemberEntry(propertySymbols[i], propertySymbols[i].Type, isField: false, typeCache);

            for (int i = 0; i < fieldSymbols.Length; i++)
                fields[i] = CreateMemberEntry(fieldSymbols[i], fieldSymbols[i].Type, isField: true, typeCache);

            ApplyRegistrationMembers(properties, fields, compilation, typeCache, isToolClass, diagnostics);
            ApplySerializationMembers(properties, fields);
            ApplyDefValMembers(properties, fields, compilation, isNode, diagnostics);

            var propertyData = ImmutableArray.CreateBuilder<GodotScriptMemberData>(properties.Length);
            foreach (var entry in properties)
                propertyData.Add(entry.ToMemberData());

            var fieldData = ImmutableArray.CreateBuilder<GodotScriptMemberData>(fields.Length);
            foreach (var entry in fields)
                fieldData.Add(entry.ToMemberData());

            return (propertyData.MoveToImmutable(), fieldData.MoveToImmutable());
        }

        private static MemberEntry CreateMemberEntry(ISymbol member, ITypeSymbol memberType, bool isField,
            MarshalUtils.TypeCache typeCache)
        {
            var attributes = member.GetAttributes();

            var propertySymbol = member as IPropertySymbol;
            var setMethod = propertySymbol?.SetMethodOrBaseSetMethod();

            var marshalType = MarshalUtils.ConvertManagedTypeToMarshalType(memberType, typeCache);

            var location = member.Locations[0];

            return new MemberEntry
            {
                Member = member,
                IsField = isField,
                Name = member.Name,
                IsIgnoredMember = attributes.Any(a => a.AttributeClass?.IsGodotIgnoreMemberAttribute() ?? false),
                IsStatic = member.IsStatic,
                IsIndexer = propertySymbol?.IsIndexer ?? false,
                HasExplicitInterfaceImplementation = propertySymbol is { ExplicitInterfaceImplementations.Length: > 0 },
                SymbolIsReadOnly = propertySymbol?.IsReadOnly ?? (member as IFieldSymbol)?.IsReadOnly ?? false,
                SymbolIsWriteOnly = propertySymbol?.IsWriteOnly ?? false,
                HasSetter = setMethod != null,
                SetterIsInitOnly = setMethod?.IsInitOnly ?? false,
                IsExport = attributes.Any(a => a.AttributeClass?.IsGodotExportAttribute() ?? false),
                IsExportToolButton = attributes.Any(a => a.AttributeClass?.IsGodotExportToolButtonAttribute() ?? false),
                MarshalType = marshalType,
                Type = GodotScriptTypeRef.Create(memberType),
                HasNodeType = marshalType != null && MemberHasNodeType(memberType, marshalType.Value),
                GroupingInfos = ImmutableArray<PropertyInfo>.Empty,
                SourcePath = location.Path(),
                SourceStartLine = location.StartLine(),
            };
        }

        /// <summary>
        /// Whether the member is part of the set of properties and fields the ScriptProperties
        /// generator registers (it excludes ignored, static, indexer and explicit interface members).
        /// </summary>
        private static bool IsRegistrationCandidate(in MemberEntry entry)
        {
            if (entry.IsIgnoredMember || entry.IsStatic || entry.MarshalType == null)
                return false;

            if (!entry.IsField && (entry.IsIndexer || entry.HasExplicitInterfaceImplementation))
                return false;

            return true;
        }

        private static void ApplyRegistrationMembers(
            MemberEntry[] properties,
            MemberEntry[] fields,
            Compilation compilation,
            MarshalUtils.TypeCache typeCache,
            bool isToolClass,
            ImmutableArray<GodotScriptDiagnostic>.Builder diagnostics)
        {
            // To retain the definition order (and display categories correctly), the generator
            // iterates over fields and properties at the same time, sorted by line number.
            List<(int Index, bool IsField)> registrationMembers = new();

            for (int i = 0; i < properties.Length; i++)
            {
                if (IsRegistrationCandidate(properties[i]))
                    registrationMembers.Add((i, false));
            }

            for (int i = 0; i < fields.Length; i++)
            {
                if (IsRegistrationCandidate(fields[i]))
                    registrationMembers.Add((i, true));
            }

            var sorted = registrationMembers
                .OrderBy(member => member.IsField ? fields[member.Index].SourcePath : properties[member.Index].SourcePath)
                .ThenBy(member => member.IsField ? fields[member.Index].SourceStartLine : properties[member.Index].SourceStartLine)
                .ToArray();

            foreach (var (index, isField) in sorted)
            {
                ref MemberEntry entry = ref isField ? ref fields[index] : ref properties[index];

                entry.IsRegistrationMember = true;
                entry.GroupingInfos = DetermineGroupingPropertyInfo(entry.Member).ToImmutableArray();

                var propertyInfo = DetermineMemberPropertyInfo(compilation, typeCache, entry.Member,
                    entry.MarshalType!.Value, diagnostics);

                if (propertyInfo != null &&
                    propertyInfo.Value.Hint == PropertyHint.ToolButton && !isToolClass)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptProperties,
                        Common.OnlyToolClassesShouldUseExportToolButtonRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));

                    propertyInfo = null;
                }

                entry.PropertyInfo = propertyInfo;
            }
        }

        private static void ApplySerializationMembers(MemberEntry[] properties, MemberEntry[] fields)
        {
            // TODO: We should still restore read-only properties after reloading assembly. Two possible ways: reflection or turn RestoreGodotObjectData into a constructor overload.
            // Ignore properties without a getter, without a setter or with an init-only setter. Godot properties must be both readable and writable.
            for (int i = 0; i < properties.Length; i++)
            {
                ref MemberEntry entry = ref properties[i];

                if (entry.IsIgnoredMember || entry.IsStatic || entry.IsIndexer ||
                    entry.HasExplicitInterfaceImplementation || entry.MarshalType == null)
                {
                    continue;
                }

                if (entry.SymbolIsReadOnly || entry.SymbolIsWriteOnly || !entry.HasSetter || entry.SetterIsInitOnly)
                    continue;

                entry.IsSerializationMember = true;
            }

            for (int i = 0; i < fields.Length; i++)
            {
                ref MemberEntry entry = ref fields[i];

                if (entry.IsIgnoredMember || entry.IsStatic || entry.MarshalType == null)
                    continue;

                if (entry.SymbolIsReadOnly)
                    continue;

                entry.IsSerializationMember = true;
            }
        }

        private static void ApplyDefValMembers(
            MemberEntry[] properties,
            MemberEntry[] fields,
            Compilation compilation,
            bool isNode,
            ImmutableArray<GodotScriptDiagnostic>.Builder diagnostics)
        {
            for (int i = 0; i < properties.Length; i++)
            {
                ref MemberEntry entry = ref properties[i];

                if (entry.IsIgnoredMember || !entry.IsExport)
                    continue;

                if (entry.IsStatic)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsStaticRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (entry.IsIndexer)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsIndexerRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                // TODO: We should still restore read-only properties after reloading assembly.
                // Two possible ways: reflection or turn RestoreGodotObjectData into a constructor overload.
                // Ignore properties without a getter, without a setter or with an init-only setter.
                // Godot properties must be both readable and writable.
                if (entry.SymbolIsWriteOnly)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedPropertyIsWriteOnlyRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (entry.SymbolIsReadOnly || !entry.HasSetter || entry.SetterIsInitOnly)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsReadOnlyRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (entry.HasExplicitInterfaceImplementation)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsExplicitInterfaceImplementationRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (entry.MarshalType == null)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberTypeIsNotSupportedRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (!isNode && entry.HasNodeType)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.OnlyNodesShouldExportNodesRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        messageArg: null));
                    continue;
                }

                entry.IsDefValMember = true;
                entry.DefaultValue = GetPropertyDefaultValue(compilation, (IPropertySymbol)entry.Member);
            }

            for (int i = 0; i < fields.Length; i++)
            {
                ref MemberEntry entry = ref fields[i];

                if (entry.IsIgnoredMember || !entry.IsExport)
                    continue;

                if (entry.IsStatic)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsStaticRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                // TODO: We should still restore read-only fields after reloading assembly. Two possible ways: reflection or turn RestoreGodotObjectData into a constructor overload.
                // Ignore properties without a getter or without a setter. Godot properties must be both readable and writable.
                if (entry.SymbolIsReadOnly)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberIsReadOnlyRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (entry.MarshalType == null)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.ExportedMemberTypeIsNotSupportedRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        entry.Member.ToDisplayString()));
                    continue;
                }

                if (!isNode && entry.HasNodeType)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptPropertyDefVal,
                        Common.OnlyNodesShouldExportNodesRule,
                        entry.Member.Locations.FirstLocationWithSourceTreeOrDefault(),
                        messageArg: null));
                    continue;
                }

                entry.IsDefValMember = true;
                entry.DefaultValue = GetFieldDefaultValue(compilation, (IFieldSymbol)entry.Member);
            }
        }

        private static bool MemberHasNodeType(ITypeSymbol memberType, MarshalType marshalType)
        {
            if (marshalType == MarshalType.GodotObjectOrDerived)
            {
                return memberType.InheritsFrom("GodotSharp", GodotClasses.Node);
            }
            if (marshalType == MarshalType.GodotObjectOrDerivedArray)
            {
                var elementType = ((IArrayTypeSymbol)memberType).ElementType;
                return elementType.InheritsFrom("GodotSharp", GodotClasses.Node);
            }
            if (memberType is INamedTypeSymbol { IsGenericType: true } genericType)
            {
                return genericType.TypeArguments
                    .Any(static typeArgument
                        => typeArgument.InheritsFrom("GodotSharp", GodotClasses.Node));
            }

            return false;
        }

        private static string? GetPropertyDefaultValue(Compilation compilation, IPropertySymbol property)
        {
            var propertyDeclarationSyntax = property.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax() as PropertyDeclarationSyntax).FirstOrDefault();

            // Fully qualify the value to avoid issues with namespaces.
            string? value = null;

            if (propertyDeclarationSyntax != null)
            {
                if (propertyDeclarationSyntax.Initializer != null)
                {
                    var sm = compilation.GetSemanticModel(propertyDeclarationSyntax.Initializer.SyntaxTree);
                    var initializerValue = propertyDeclarationSyntax.Initializer.Value;
                    if (!IsStaticallyResolvable(initializerValue, sm))
                        value = "default";
                    else
                        value = propertyDeclarationSyntax.Initializer.Value.FullQualifiedSyntax(sm);
                }
                else
                {
                    var propertyGet = propertyDeclarationSyntax.AccessorList?.Accessors
                        .FirstOrDefault(a => a.Keyword.IsKind(SyntaxKind.GetKeyword));
                    if (propertyGet != null)
                    {
                        if (propertyGet.ExpressionBody != null)
                        {
                            if (propertyGet.ExpressionBody.Expression is IdentifierNameSyntax identifierNameSyntax)
                            {
                                value = GetFieldInitializerValue(compilation, identifierNameSyntax);
                            }
                        }
                        else
                        {
                            var returns = propertyGet.DescendantNodes().OfType<ReturnStatementSyntax>();
                            if (returns.Count() == 1)
                            {
                                // Generate only single return
                                var returnStatementSyntax = returns.Single();
                                if (returnStatementSyntax.Expression is IdentifierNameSyntax identifierNameSyntax)
                                {
                                    value = GetFieldInitializerValue(compilation, identifierNameSyntax);
                                }
                            }
                        }
                    }
                }
            }

            return value;
        }

        private static string? GetFieldInitializerValue(Compilation compilation, IdentifierNameSyntax identifierNameSyntax)
        {
            var sm = compilation.GetSemanticModel(identifierNameSyntax.SyntaxTree);
            var fieldSymbol = sm.GetSymbolInfo(identifierNameSyntax).Symbol as IFieldSymbol;
            EqualsValueClauseSyntax? initializer = fieldSymbol?.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Select(s => s.Initializer)
                .FirstOrDefault(i => i != null);

            if (initializer == null)
                return null;

            sm = compilation.GetSemanticModel(initializer.SyntaxTree);
            return initializer.Value.FullQualifiedSyntax(sm);
        }

        private static string? GetFieldDefaultValue(Compilation compilation, IFieldSymbol field)
        {
            EqualsValueClauseSyntax? initializer = field.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Select(s => s.Initializer)
                .FirstOrDefault(i => i != null);

            // This needs to be fully qualified to avoid issues with namespaces.
            string? value = null;

            if (initializer != null)
            {
                var sm = compilation.GetSemanticModel(initializer.SyntaxTree);
                var initializerValue = initializer.Value;
                if (!IsStaticallyResolvable(initializerValue, sm))
                    value = "default";
                else
                    value = initializer.Value.FullQualifiedSyntax(sm);
            }

            return value;
        }

        private static bool IsStaticallyResolvable(ExpressionSyntax expression, SemanticModel semanticModel)
        {
            // Find non-static node in expression
            foreach (SyntaxNode descendant in expression.DescendantNodesAndSelf())
            {
                // Constant nodes are static
                if (semanticModel.GetConstantValue(descendant).HasValue)
                {
                    continue;
                }

                // Check non-static symbol
                SymbolInfo symbolInfo = semanticModel.GetSymbolInfo(descendant);
                if (symbolInfo.Symbol is ISymbol symbol)
                {
                    if (symbol.Kind is SymbolKind.Local or SymbolKind.Parameter)
                    {
                        return false;
                    }
                }
            }

            // No non-static nodes found
            return true;
        }

        #endregion

        #region Property info of exported members

        private static IEnumerable<PropertyInfo> DetermineGroupingPropertyInfo(ISymbol memberSymbol)
        {
            foreach (var attr in memberSymbol.GetAttributes())
            {
                PropertyUsageFlags? propertyUsage = attr.AttributeClass?.FullQualifiedNameOmitGlobal() switch
                {
                    GodotClasses.ExportCategoryAttr => PropertyUsageFlags.Category,
                    GodotClasses.ExportGroupAttr => PropertyUsageFlags.Group,
                    GodotClasses.ExportSubgroupAttr => PropertyUsageFlags.Subgroup,
                    _ => null
                };

                if (propertyUsage is null)
                    continue;

                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string name)
                {
                    string? hintString = null;
                    if (propertyUsage != PropertyUsageFlags.Category && attr.ConstructorArguments.Length > 1)
                        hintString = attr.ConstructorArguments[1].Value?.ToString();

                    yield return new PropertyInfo(VariantType.Nil, name, PropertyHint.None, hintString,
                        propertyUsage.Value, true);
                }
            }
        }

        private static PropertyInfo? DetermineMemberPropertyInfo(
            Compilation compilation,
            MarshalUtils.TypeCache typeCache,
            ISymbol memberSymbol,
            MarshalType marshalType,
            ImmutableArray<GodotScriptDiagnostic>.Builder diagnostics)
        {
            var exportAttr = memberSymbol.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.IsGodotExportAttribute() ?? false);

            var exportToolButtonAttr = memberSymbol.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.IsGodotExportToolButtonAttribute() ?? false);

            if (exportAttr != null && exportToolButtonAttr != null)
            {
                diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptProperties,
                    Common.ExportToolButtonShouldNotBeUsedWithExportRule,
                    memberSymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                    memberSymbol.ToDisplayString()));
                return null;
            }

            var propertySymbol = memberSymbol as IPropertySymbol;
            var fieldSymbol = memberSymbol as IFieldSymbol;

            if (exportAttr != null && propertySymbol != null)
            {
                if (propertySymbol.GetMethodOrBaseGetMethod() is null ||
                    propertySymbol.SetMethodOrBaseSetMethod() is not { IsInitOnly: false })
                {
                    // Exports can be neither read-only nor write-only but the diagnostic errors for properties are already
                    // reported by ScriptPropertyDefValGenerator.cs so just quit early here.
                    return null;
                }
            }

            if (exportToolButtonAttr != null && propertySymbol != null && propertySymbol.GetMethod == null)
            {
                diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptProperties,
                    Common.ExportedPropertyIsWriteOnlyRule,
                    propertySymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                    propertySymbol.ToDisplayString()));
                return null;
            }

            if (exportToolButtonAttr != null && propertySymbol != null)
            {
                if (!PropertyIsExpressionBodiedAndReturnsNewCallable(compilation, propertySymbol))
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptProperties,
                        Common.ExportToolButtonMustBeExpressionBodiedProperty,
                        propertySymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                        propertySymbol.ToDisplayString()));
                    return null;
                }
            }

            var memberType = propertySymbol?.Type ?? fieldSymbol!.Type;

            var memberVariantType = MarshalUtils.ConvertMarshalTypeToVariantType(marshalType)!.Value;
            string memberName = memberSymbol.Name;

            string? className = null;
            if (memberVariantType == VariantType.Object && memberType is INamedTypeSymbol namedTypeSymbol)
            {
                className = namedTypeSymbol.GetPropertyInfoClassName();
            }

            string? hintString = null;

            if (exportToolButtonAttr != null)
            {
                if (memberVariantType != VariantType.Callable)
                {
                    diagnostics.Add(new GodotScriptDiagnostic(GodotGeneratorKind.ScriptProperties,
                        Common.ExportToolButtonIsNotCallableRule,
                        memberSymbol.Locations.FirstLocationWithSourceTreeOrDefault(),
                        memberSymbol.ToDisplayString()));
                    return null;
                }

                hintString = exportToolButtonAttr.ConstructorArguments[0].Value?.ToString() ?? "";
                foreach (var namedArgument in exportToolButtonAttr.NamedArguments)
                {
                    if (namedArgument is { Key: "Icon", Value.Value: string { Length: > 0 } })
                    {
                        hintString += $",{namedArgument.Value.Value}";
                    }
                }

                return new PropertyInfo(memberVariantType, memberName, PropertyHint.ToolButton,
                    hintString: hintString, PropertyUsageFlags.Editor, exported: true);
            }

            if (exportAttr == null)
            {
                return new PropertyInfo(memberVariantType, memberName, PropertyHint.None,
                    hintString: hintString, PropertyUsageFlags.ScriptVariable, className, exported: false);
            }

            var constructorArguments = exportAttr.ConstructorArguments;

            if (!TryGetMemberExportHint(typeCache, memberType, exportAttr, memberVariantType,
                    isTypeArgument: false, out var hint, out hintString))
            {
                if (constructorArguments.Length > 0)
                {
                    var hintValue = exportAttr.ConstructorArguments[0].Value;

                    hint = hintValue switch
                    {
                        null => PropertyHint.None,
                        int intValue => (PropertyHint)intValue,
                        _ => (PropertyHint)(long)hintValue
                    };

                    hintString = constructorArguments.Length > 1
                        ? exportAttr.ConstructorArguments[1].Value?.ToString()
                        : null;
                }
                else
                {
                    hint = PropertyHint.None;
                }
            }

            var propUsage = PropertyUsageFlags.Default;

            if (constructorArguments.Length > 2)
            {
                var usageValue = exportAttr.ConstructorArguments[2].Value;

                propUsage = usageValue switch
                {
                    null => PropertyUsageFlags.Default,
                    int intValue => (PropertyUsageFlags)intValue,
                    _ => (PropertyUsageFlags)(long)usageValue
                };
            }

            propUsage |= PropertyUsageFlags.ScriptVariable;

            if (memberVariantType == VariantType.Nil)
                propUsage |= PropertyUsageFlags.NilIsVariant;

            return new PropertyInfo(memberVariantType, memberName,
                hint, hintString, propUsage, className, exported: true);
        }

        private static bool PropertyIsExpressionBodiedAndReturnsNewCallable(Compilation compilation,
            IPropertySymbol? propertySymbol)
        {
            if (propertySymbol == null)
            {
                return false;
            }

            var propertyDeclarationSyntax = propertySymbol.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax() as PropertyDeclarationSyntax).FirstOrDefault();
            if (propertyDeclarationSyntax == null || propertyDeclarationSyntax.Initializer != null)
            {
                return false;
            }

            if (propertyDeclarationSyntax.AccessorList != null)
            {
                var accessors = propertyDeclarationSyntax.AccessorList.Accessors;
                foreach (var accessor in accessors)
                {
                    if (!accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
                    {
                        // Only getters are allowed.
                        return false;
                    }

                    if (!ExpressionBodyReturnsNewCallable(compilation, accessor.ExpressionBody))
                    {
                        return false;
                    }
                }
            }
            else if (!ExpressionBodyReturnsNewCallable(compilation, propertyDeclarationSyntax.ExpressionBody))
            {
                return false;
            }

            return true;

            static bool ExpressionBodyReturnsNewCallable(Compilation compilation,
                ArrowExpressionClauseSyntax? expressionSyntax)
            {
                if (expressionSyntax == null)
                {
                    return false;
                }

                var semanticModel = compilation.GetSemanticModel(expressionSyntax.SyntaxTree);

                switch (expressionSyntax.Expression)
                {
                    case ImplicitObjectCreationExpressionSyntax creationExpression:
                        // We already validate that the property type must be 'Callable'
                        // so we can assume this constructor is valid.
                        return true;

                    case ObjectCreationExpressionSyntax creationExpression:
                        var typeSymbol = semanticModel.GetSymbolInfo(creationExpression.Type).Symbol as ITypeSymbol;
                        if (typeSymbol != null)
                        {
                            return typeSymbol.FullQualifiedNameOmitGlobal() == GodotClasses.Callable;
                        }

                        break;

                    case InvocationExpressionSyntax invocationExpression:
                        var methodSymbol =
                            semanticModel.GetSymbolInfo(invocationExpression).Symbol as IMethodSymbol;
                        if (methodSymbol != null && methodSymbol.Name == "From")
                        {
                            return methodSymbol.ContainingType.FullQualifiedNameOmitGlobal() ==
                                   GodotClasses.Callable;
                        }

                        break;
                }

                return false;
            }
        }

        private static bool TryGetMemberExportHint(
            MarshalUtils.TypeCache typeCache,
            ITypeSymbol type, AttributeData exportAttr,
            VariantType variantType, bool isTypeArgument,
            out PropertyHint hint, out string? hintString
        )
        {
            hint = PropertyHint.None;
            hintString = null;

            if (variantType == VariantType.Nil)
                return true; // Variant, no export hint

            if (variantType == VariantType.Int &&
                type.IsValueType && type.TypeKind == TypeKind.Enum)
            {
                bool hasFlagsAttr = type.GetAttributes()
                    .Any(a => a.AttributeClass?.IsSystemFlagsAttribute() ?? false);

                hint = hasFlagsAttr ? PropertyHint.Flags : PropertyHint.Enum;

                var members = type.GetMembers();

                var enumFields = members
                    .Where(s => s.Kind == SymbolKind.Field && s.IsStatic &&
                                s.DeclaredAccessibility == Accessibility.Public &&
                                !s.IsImplicitlyDeclared)
                    .Cast<IFieldSymbol>().ToArray();

                var hintStringBuilder = new System.Text.StringBuilder();
                var nameOnlyHintStringBuilder = new System.Text.StringBuilder();

                // True: enum Foo { Bar, Baz, Qux }
                // True: enum Foo { Bar = 0, Baz = 1, Qux = 2 }
                // False: enum Foo { Bar = 0, Baz = 7, Qux = 5 }
                bool usesDefaultValues = true;

                for (int i = 0; i < enumFields.Length; i++)
                {
                    var enumField = enumFields[i];

                    if (i > 0)
                    {
                        hintStringBuilder.Append(",");
                        nameOnlyHintStringBuilder.Append(",");
                    }

                    string enumFieldName = enumField.Name;
                    hintStringBuilder.Append(enumFieldName);
                    nameOnlyHintStringBuilder.Append(enumFieldName);

                    long val = enumField.ConstantValue switch
                    {
                        sbyte v => v,
                        short v => v,
                        int v => v,
                        long v => v,
                        byte v => v,
                        ushort v => v,
                        uint v => v,
                        ulong v => (long)v,
                        _ => 0
                    };

                    uint expectedVal = (uint)(hint == PropertyHint.Flags ? 1 << i : i);
                    if (val != expectedVal)
                        usesDefaultValues = false;

                    hintStringBuilder.Append(":");
                    hintStringBuilder.Append(val);
                }

                hintString = !usesDefaultValues
                    ? hintStringBuilder.ToString()
                    :
                    // If we use the format NAME:VAL, that's what the editor displays.
                    // That's annoying if the user is not using custom values for the enum constants.
                    // This may not be needed in the future if the editor is changed to not display values.
                    nameOnlyHintStringBuilder.ToString();

                return true;
            }

            if (variantType == VariantType.String && MarshalUtils.IsAssetReferenceType(type))
            {
                var targetType = ((INamedTypeSymbol)type).TypeArguments[0];
                hint = PropertyHint.AssetReference;
                if (targetType is INamedTypeSymbol targetNamedType &&
                    targetNamedType.InheritsFrom("GodotSharp", GodotClasses.Resource))
                {
                    hintString = GetTypeName(targetNamedType);
                }
                else
                {
                    hintString = "Resource";
                }

                return true;
            }

            if (variantType == VariantType.Object && type is INamedTypeSymbol memberNamedType)
            {
                if (TryGetNodeOrResourceType(exportAttr, out hint, out hintString))
                {
                    return true;
                }

                if (memberNamedType.InheritsFrom("GodotSharp", "Godot.Resource"))
                {
                    hint = PropertyHint.ResourceType;
                    hintString = memberNamedType.GetPropertyInfoClassName();

                    return true;
                }

                if (memberNamedType.InheritsFrom("GodotSharp", "Godot.Node"))
                {
                    hint = PropertyHint.NodeType;
                    hintString = memberNamedType.GetPropertyInfoClassName();

                    return true;
                }
            }

            static bool TryGetNodeOrResourceType(AttributeData exportAttr, out PropertyHint hint,
                out string? hintString)
            {
                hint = PropertyHint.None;
                hintString = null;

                if (exportAttr.ConstructorArguments.Length <= 1) return false;

                var hintValue = exportAttr.ConstructorArguments[0].Value;

                var hintEnum = hintValue switch
                {
                    null => PropertyHint.None,
                    int intValue => (PropertyHint)intValue,
                    _ => (PropertyHint)(long)hintValue
                };

                if (!hintEnum.HasFlag(PropertyHint.NodeType) && !hintEnum.HasFlag(PropertyHint.ResourceType))
                    return false;

                var hintStringValue = exportAttr.ConstructorArguments[1].Value?.ToString();
                if (string.IsNullOrWhiteSpace(hintStringValue))
                {
                    return false;
                }

                hint = hintEnum;
                hintString = hintStringValue;

                return true;
            }

            static string GetTypeName(INamedTypeSymbol memberSymbol)
            {
                if (memberSymbol.GetAttributes()
                    .Any(a => a.AttributeClass?.IsGodotGlobalClassAttribute() ?? false))
                {
                    return memberSymbol.Name;
                }

                return memberSymbol.GetGodotScriptNativeClassName()!;
            }

            static bool GetStringArrayEnumHint(VariantType elementVariantType,
                AttributeData exportAttr, out string? hintString)
            {
                var constructorArguments = exportAttr.ConstructorArguments;

                if (constructorArguments.Length > 0)
                {
                    var presetHintValue = exportAttr.ConstructorArguments[0].Value;

                    PropertyHint presetHint = presetHintValue switch
                    {
                        null => PropertyHint.None,
                        int intValue => (PropertyHint)intValue,
                        _ => (PropertyHint)(long)presetHintValue
                    };

                    if (presetHint == PropertyHint.Enum)
                    {
                        string? presetHintString = constructorArguments.Length > 1
                            ? exportAttr.ConstructorArguments[1].Value?.ToString()
                            : null;

                        hintString = (int)elementVariantType + "/" + (int)PropertyHint.Enum + ":";

                        if (presetHintString != null)
                            hintString += presetHintString;

                        return true;
                    }
                }

                hintString = null;
                return false;
            }

            if (!isTypeArgument && variantType == VariantType.Array)
            {
                var elementType = MarshalUtils.GetArrayElementType(type);

                if (elementType == null)
                    return false; // Non-generic Array, so there's no hint to add.

                if (elementType.TypeKind == TypeKind.TypeParameter)
                    return false; // The generic is not constructed, we can't really hint anything.

                var elementMarshalType = MarshalUtils.ConvertManagedTypeToMarshalType(elementType, typeCache)!.Value;
                var elementVariantType = MarshalUtils.ConvertMarshalTypeToVariantType(elementMarshalType)!.Value;

                bool isPresetHint = false;

                if (elementVariantType == VariantType.String || elementVariantType == VariantType.StringName)
                    isPresetHint = GetStringArrayEnumHint(elementVariantType, exportAttr, out hintString);

                if (!isPresetHint)
                {
                    bool hintRes = TryGetMemberExportHint(typeCache, elementType,
                        exportAttr, elementVariantType, isTypeArgument: true,
                        out var elementHint, out var elementHintString);

                    // Format: type/hint:hint_string
                    if (hintRes)
                    {
                        hintString = (int)elementVariantType + "/" + (int)elementHint + ":";

                        if (elementHintString != null)
                            hintString += elementHintString;
                    }
                    else
                    {
                        hintString = (int)elementVariantType + "/" + (int)PropertyHint.None + ":";
                    }
                }

                hint = PropertyHint.TypeString;

                return hintString != null;
            }

            if (!isTypeArgument && variantType == VariantType.PackedStringArray)
            {
                if (GetStringArrayEnumHint(VariantType.String, exportAttr, out hintString))
                {
                    hint = PropertyHint.TypeString;
                    return true;
                }
            }

            if (!isTypeArgument && variantType == VariantType.Dictionary)
            {
                var elementTypes = MarshalUtils.GetGenericElementTypes(type);

                if (elementTypes == null)
                    return false; // Non-generic Dictionary, so there's no hint to add
                System.Diagnostics.Debug.Assert(elementTypes.Length == 2);

                var keyElementMarshalType = MarshalUtils.ConvertManagedTypeToMarshalType(elementTypes[0], typeCache);
                var valueElementMarshalType = MarshalUtils.ConvertManagedTypeToMarshalType(elementTypes[1], typeCache);

                if (keyElementMarshalType == null || valueElementMarshalType == null)
                {
                    // To maintain compatibility with previous versions of Godot before 4.4,
                    // we must preserve the old behavior for generic dictionaries with non-marshallable
                    // generic type arguments.
                    return false;
                }

                var keyElementVariantType =
                    MarshalUtils.ConvertMarshalTypeToVariantType(keyElementMarshalType.Value)!.Value;
                var keyIsPresetHint = false;
                var keyHintString = (string?)null;

                if (keyElementVariantType == VariantType.String || keyElementVariantType == VariantType.StringName)
                    keyIsPresetHint = GetStringArrayEnumHint(keyElementVariantType, exportAttr, out keyHintString);

                if (!keyIsPresetHint)
                {
                    bool hintRes = TryGetMemberExportHint(typeCache, elementTypes[0],
                        exportAttr, keyElementVariantType, isTypeArgument: true,
                        out var keyElementHint, out var keyElementHintString);

                    // Format: type/hint:hint_string
                    if (hintRes)
                    {
                        keyHintString = (int)keyElementVariantType + "/" + (int)keyElementHint + ":";

                        if (keyElementHintString != null)
                            keyHintString += keyElementHintString;
                    }
                    else
                    {
                        keyHintString = (int)keyElementVariantType + "/" + (int)PropertyHint.None + ":";
                    }
                }

                var valueElementVariantType =
                    MarshalUtils.ConvertMarshalTypeToVariantType(valueElementMarshalType.Value)!.Value;
                var valueIsPresetHint = false;
                var valueHintString = (string?)null;

                if (valueElementVariantType == VariantType.String || valueElementVariantType == VariantType.StringName)
                    valueIsPresetHint =
                        GetStringArrayEnumHint(valueElementVariantType, exportAttr, out valueHintString);

                if (!valueIsPresetHint)
                {
                    bool hintRes = TryGetMemberExportHint(typeCache, elementTypes[1],
                        exportAttr, valueElementVariantType, isTypeArgument: true,
                        out var valueElementHint, out var valueElementHintString);

                    // Format: type/hint:hint_string
                    if (hintRes)
                    {
                        valueHintString = (int)valueElementVariantType + "/" + (int)valueElementHint + ":";

                        if (valueElementHintString != null)
                            valueHintString += valueElementHintString;
                    }
                    else
                    {
                        valueHintString = (int)valueElementVariantType + "/" + (int)PropertyHint.None + ":";
                    }
                }

                hint = PropertyHint.TypeString;

                hintString = keyHintString != null && valueHintString != null
                    ? $"{keyHintString};{valueHintString}"
                    : null;
                return hintString != null;
            }

            return false;
        }

        #endregion
    }
}
