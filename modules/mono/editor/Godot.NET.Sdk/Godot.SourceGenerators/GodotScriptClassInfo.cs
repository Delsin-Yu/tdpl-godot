using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Godot.SourceGenerators
{
    /// <summary>
    /// Identifies which source generator a diagnostic belongs to, so that every generator can
    /// report only the diagnostics it is responsible for.
    /// </summary>
    internal enum GodotGeneratorKind
    {
        ScriptMethods,
        ScriptProperties,
        ScriptSignals,
        ScriptSerialization,
        ScriptPropertyDefVal,
        ScriptPathAttribute,
    }

    internal static class GodotModelEquality
    {
        public static bool SequenceEqual<T>(ImmutableArray<T> left, ImmutableArray<T> right)
        {
            if (left.IsDefault || right.IsDefault)
                return left.IsDefault && right.IsDefault;

            if (left.Length != right.Length)
                return false;

            for (int i = 0; i < left.Length; i++)
            {
                if (!EqualityComparer<T>.Default.Equals(left[i], right[i]))
                    return false;
            }

            return true;
        }

        public static int SequenceHash<T>(ImmutableArray<T> items)
        {
            if (items.IsDefault)
                return 0;

            int hash = 17;

            foreach (var item in items)
            {
                unchecked
                {
                    hash = (hash * 31) + (item is null ? 0 : item.GetHashCode());
                }
            }

            return hash;
        }

        public static int Combine(int hash, int value)
        {
            unchecked
            {
                return (hash * 31) ^ value;
            }
        }

        public static int Combine(int hash, string? value)
            => Combine(hash, value?.GetHashCode() ?? 0);

        public static int Combine(int hash, bool value)
            => Combine(hash, value ? 1 : 0);

        public static int Combine<T>(int hash, T value)
            => Combine(hash, value is null ? 0 : EqualityComparer<T>.Default.GetHashCode(value));

        public static int CombineNullable<T>(int hash, T? value)
            where T : struct
            => Combine(hash, value.HasValue ? EqualityComparer<T>.Default.GetHashCode(value.GetValueOrDefault()) : 0);

        public static int CombineSequence<T>(int hash, ImmutableArray<T> items)
            => Combine(hash, SequenceHash(items));

        public static bool EqualsNullable<T>(T? left, T? right)
            where T : struct
            => left.HasValue == right.HasValue
               && EqualityComparer<T>.Default.Equals(left.GetValueOrDefault(), right.GetValueOrDefault());
    }

    /// <summary>
    /// A diagnostic collected while analyzing a Godot script class, tagged with the generator
    /// that must report it.
    /// </summary>
    internal readonly struct GodotScriptDiagnostic : IEquatable<GodotScriptDiagnostic>
    {
        public GodotScriptDiagnostic(GodotGeneratorKind generator, DiagnosticDescriptor descriptor,
            Location? location, string? messageArg)
        {
            Generator = generator;
            Descriptor = descriptor;
            Location = location;
            MessageArg = messageArg;
        }

        public GodotGeneratorKind Generator { get; }
        public DiagnosticDescriptor Descriptor { get; }
        public Location? Location { get; }

        /// <summary>Every rule in this project has at most one message argument.</summary>
        public string? MessageArg { get; }

        public Diagnostic ToDiagnostic()
            => MessageArg == null
                ? Diagnostic.Create(Descriptor, Location)
                : Diagnostic.Create(Descriptor, Location, MessageArg);

        public bool Equals(GodotScriptDiagnostic other)
            => Generator == other.Generator
               && Descriptor.Id == other.Descriptor.Id
               && Equals(Location, other.Location)
               && MessageArg == other.MessageArg;

        public override bool Equals(object? obj)
            => obj is GodotScriptDiagnostic other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, (int)Generator);
            hash = GodotModelEquality.Combine(hash, Descriptor.Id);
            hash = GodotModelEquality.Combine(hash, Location?.GetHashCode() ?? 0);
            hash = GodotModelEquality.Combine(hash, MessageArg);
            return hash;
        }
    }

    /// <summary>
    /// The pieces of a type symbol that the generators need to emit marshalling expressions and
    /// type names. This is a value snapshot of the symbol, so it can live in the incremental
    /// pipeline without keeping any Roslyn symbol (or compilation) alive.
    /// </summary>
    internal readonly struct GodotScriptTypeRef : IEquatable<GodotScriptTypeRef>
    {
        public GodotScriptTypeRef(string fullName, string? elementFullName, string? elementTypeArg0FullName,
            string? typeArg0FullName, string? typeArg1FullName, bool isEnum, string? enumUnderlyingFullName)
        {
            FullName = fullName;
            ElementFullName = elementFullName;
            ElementTypeArg0FullName = elementTypeArg0FullName;
            TypeArg0FullName = typeArg0FullName;
            TypeArg1FullName = typeArg1FullName;
            IsEnum = isEnum;
            EnumUnderlyingFullName = enumUnderlyingFullName;
        }

        /// <summary>Fully qualified name including the <c>global::</c> prefix.</summary>
        public string FullName { get; }

        /// <summary>Element type of an array type, otherwise <see langword="null"/>.</summary>
        public string? ElementFullName { get; }

        /// <summary>First type argument of an array element type, otherwise <see langword="null"/>.</summary>
        public string? ElementTypeArg0FullName { get; }

        public string? TypeArg0FullName { get; }
        public string? TypeArg1FullName { get; }
        public bool IsEnum { get; }
        public string? EnumUnderlyingFullName { get; }

        public static GodotScriptTypeRef Create(ITypeSymbol type)
        {
            string fullName = type.FullQualifiedNameIncludeGlobal();

            string? elementFullName = null;
            string? elementTypeArg0FullName = null;

            if (type is IArrayTypeSymbol arrayType)
            {
                elementFullName = arrayType.ElementType.FullQualifiedNameIncludeGlobal();

                if (arrayType.ElementType is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: > 0 } elementType)
                    elementTypeArg0FullName = elementType.TypeArguments[0].FullQualifiedNameIncludeGlobal();
            }

            string? typeArg0FullName = null;
            string? typeArg1FullName = null;

            if (type is INamedTypeSymbol { IsGenericType: true } namedType)
            {
                if (namedType.TypeArguments.Length > 0)
                    typeArg0FullName = namedType.TypeArguments[0].FullQualifiedNameIncludeGlobal();

                if (namedType.TypeArguments.Length > 1)
                    typeArg1FullName = namedType.TypeArguments[1].FullQualifiedNameIncludeGlobal();
            }

            bool isEnum = type.TypeKind == TypeKind.Enum;
            string? enumUnderlyingFullName = isEnum
                ? ((INamedTypeSymbol)type).EnumUnderlyingType?.FullQualifiedNameIncludeGlobal()
                : null;

            return new GodotScriptTypeRef(fullName, elementFullName, elementTypeArg0FullName,
                typeArg0FullName, typeArg1FullName, isEnum, enumUnderlyingFullName);
        }

        public bool Equals(GodotScriptTypeRef other)
            => FullName == other.FullName
               && ElementFullName == other.ElementFullName
               && ElementTypeArg0FullName == other.ElementTypeArg0FullName
               && TypeArg0FullName == other.TypeArg0FullName
               && TypeArg1FullName == other.TypeArg1FullName
               && IsEnum == other.IsEnum
               && EnumUnderlyingFullName == other.EnumUnderlyingFullName;

        public override bool Equals(object? obj)
            => obj is GodotScriptTypeRef other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, FullName);
            hash = GodotModelEquality.Combine(hash, ElementFullName);
            hash = GodotModelEquality.Combine(hash, ElementTypeArg0FullName);
            hash = GodotModelEquality.Combine(hash, TypeArg0FullName);
            hash = GodotModelEquality.Combine(hash, TypeArg1FullName);
            hash = GodotModelEquality.Combine(hash, IsEnum);
            hash = GodotModelEquality.Combine(hash, EnumUnderlyingFullName);
            return hash;
        }
    }

    internal readonly struct GodotScriptParameter : IEquatable<GodotScriptParameter>
    {
        public GodotScriptParameter(string name, GodotScriptTypeRef type, MarshalType marshalType)
        {
            Name = name;
            Type = type;
            MarshalType = marshalType;
        }

        public string Name { get; }
        public GodotScriptTypeRef Type { get; }
        public MarshalType MarshalType { get; }

        public bool Equals(GodotScriptParameter other)
            => Name == other.Name && Type.Equals(other.Type) && MarshalType == other.MarshalType;

        public override bool Equals(object? obj)
            => obj is GodotScriptParameter other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, Type);
            hash = GodotModelEquality.Combine(hash, (int)MarshalType);
            return hash;
        }
    }

    /// <summary>
    /// A method that is visible to Godot, with everything needed to emit its trampoline.
    /// </summary>
    internal readonly struct GodotScriptMethodData : IEquatable<GodotScriptMethodData>
    {
        public GodotScriptMethodData(string name, bool isStatic, ImmutableArray<GodotScriptParameter> parameters,
            bool hasReturn, GodotScriptTypeRef returnType, MarshalType returnMarshalType,
            MethodInfo info, string castTypeFullName, string? overriddenTypeFullName)
        {
            Name = name;
            IsStatic = isStatic;
            Parameters = parameters;
            HasReturn = hasReturn;
            ReturnType = returnType;
            ReturnMarshalType = returnMarshalType;
            Info = info;
            CastTypeFullName = castTypeFullName;
            OverriddenTypeFullName = overriddenTypeFullName;
        }

        public string Name { get; }
        public bool IsStatic { get; }
        public ImmutableArray<GodotScriptParameter> Parameters { get; }
        public bool HasReturn { get; }
        public GodotScriptTypeRef ReturnType { get; }
        public MarshalType ReturnMarshalType { get; }
        public MethodInfo Info { get; }

        /// <summary>Type the trampoline casts the Godot object to before invoking the method.</summary>
        public string CastTypeFullName { get; }

        /// <summary>
        /// When the method overrides a native virtual method, the declaring native type also gets
        /// a trampoline entry.
        /// </summary>
        public string? OverriddenTypeFullName { get; }

        public int ParameterCount => Parameters.Length;

        public bool Equals(GodotScriptMethodData other)
            => Name == other.Name
               && IsStatic == other.IsStatic
               && GodotModelEquality.SequenceEqual(Parameters, other.Parameters)
               && HasReturn == other.HasReturn
               && ReturnType.Equals(other.ReturnType)
               && ReturnMarshalType == other.ReturnMarshalType
               && Info.Equals(other.Info)
               && CastTypeFullName == other.CastTypeFullName
               && OverriddenTypeFullName == other.OverriddenTypeFullName;

        public override bool Equals(object? obj)
            => obj is GodotScriptMethodData other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, IsStatic);
            hash = GodotModelEquality.CombineSequence(hash, Parameters);
            hash = GodotModelEquality.Combine(hash, HasReturn);
            hash = GodotModelEquality.Combine(hash, ReturnType);
            hash = GodotModelEquality.Combine(hash, (int)ReturnMarshalType);
            hash = GodotModelEquality.Combine(hash, Info);
            hash = GodotModelEquality.Combine(hash, CastTypeFullName);
            hash = GodotModelEquality.Combine(hash, OverriddenTypeFullName);
            return hash;
        }
    }

    /// <summary>
    /// A property or field of a Godot script class, with every flag the generators filter on.
    /// </summary>
    internal readonly struct GodotScriptMemberData : IEquatable<GodotScriptMemberData>
    {
        public GodotScriptMemberData(string name, bool isIgnoredMember, bool isStatic, bool isIndexer,
            bool hasExplicitInterfaceImplementation, bool symbolIsReadOnly, bool symbolIsWriteOnly,
            bool hasSetter, bool setterIsInitOnly, bool isExport, bool isExportToolButton,
            MarshalType? marshalType, GodotScriptTypeRef type,
            bool isRegistrationMember, bool isSerializationMember, bool isDefValMember, bool hasNodeType,
            string? defaultValue, ImmutableArray<PropertyInfo> groupingInfos,
            PropertyInfo? propertyInfo, string sourcePath, int sourceStartLine)
        {
            Name = name;
            IsIgnoredMember = isIgnoredMember;
            IsStatic = isStatic;
            IsIndexer = isIndexer;
            HasExplicitInterfaceImplementation = hasExplicitInterfaceImplementation;
            SymbolIsReadOnly = symbolIsReadOnly;
            SymbolIsWriteOnly = symbolIsWriteOnly;
            HasSetter = hasSetter;
            SetterIsInitOnly = setterIsInitOnly;
            IsExport = isExport;
            IsExportToolButton = isExportToolButton;
            MarshalType = marshalType;
            Type = type;
            IsRegistrationMember = isRegistrationMember;
            IsSerializationMember = isSerializationMember;
            IsDefValMember = isDefValMember;
            HasNodeType = hasNodeType;
            DefaultValue = defaultValue;
            GroupingInfos = groupingInfos;
            PropertyInfo = propertyInfo;
            SourcePath = sourcePath;
            SourceStartLine = sourceStartLine;
        }

        public string Name { get; }
        public bool IsIgnoredMember { get; }
        public bool IsStatic { get; }
        public bool IsIndexer { get; }
        public bool HasExplicitInterfaceImplementation { get; }

        /// <summary><see cref="IPropertySymbol.IsReadOnly"/> or <see cref="IFieldSymbol.IsReadOnly"/>.</summary>
        public bool SymbolIsReadOnly { get; }

        /// <summary><see cref="IPropertySymbol.IsWriteOnly"/>.</summary>
        public bool SymbolIsWriteOnly { get; }

        /// <summary>Whether the property has a setter (including a base property setter).</summary>
        public bool HasSetter { get; }

        /// <summary>Whether the setter (or the base setter) is init-only.</summary>
        public bool SetterIsInitOnly { get; }

        /// <summary>The read-only check used when generating property trampolines.</summary>
        public bool IsReadOnlyOrInitOnly => SymbolIsReadOnly || SetterIsInitOnly;

        public bool IsExport { get; }
        public bool IsExportToolButton { get; }

        /// <summary><see langword="null"/> when the member type can't be marshalled.</summary>
        public MarshalType? MarshalType { get; }

        public GodotScriptTypeRef Type { get; }

        /// <summary>Whether the ScriptProperties generator registers this member.</summary>
        public bool IsRegistrationMember { get; }

        /// <summary>Whether the ScriptSerialization generator saves and restores this member.</summary>
        public bool IsSerializationMember { get; }

        /// <summary>Whether the ScriptPropertyDefVal generator emits a default value for this member.</summary>
        public bool IsDefValMember { get; }

        /// <summary>Whether the member type is a Node (or a collection of Nodes), for GD0107.</summary>
        public bool HasNodeType { get; }

        /// <summary>Default value expression for GD exports, already fully qualified.</summary>
        public string? DefaultValue { get; }

        /// <summary>Property infos for <c>[ExportCategory]</c>, <c>[ExportGroup]</c> and <c>[ExportSubgroup]</c>.</summary>
        public ImmutableArray<PropertyInfo> GroupingInfos { get; }

        /// <summary>The registered property info, or <see langword="null"/> if the member is skipped.</summary>
        public PropertyInfo? PropertyInfo { get; }

        public string SourcePath { get; }
        public int SourceStartLine { get; }

        public bool Equals(GodotScriptMemberData other)
            => Name == other.Name
               && IsIgnoredMember == other.IsIgnoredMember
               && IsStatic == other.IsStatic
               && IsIndexer == other.IsIndexer
               && HasExplicitInterfaceImplementation == other.HasExplicitInterfaceImplementation
               && SymbolIsReadOnly == other.SymbolIsReadOnly
               && SymbolIsWriteOnly == other.SymbolIsWriteOnly
               && HasSetter == other.HasSetter
               && SetterIsInitOnly == other.SetterIsInitOnly
               && IsExport == other.IsExport
               && IsExportToolButton == other.IsExportToolButton
               && GodotModelEquality.EqualsNullable(MarshalType, other.MarshalType)
               && Type.Equals(other.Type)
               && IsRegistrationMember == other.IsRegistrationMember
               && IsSerializationMember == other.IsSerializationMember
               && IsDefValMember == other.IsDefValMember
               && HasNodeType == other.HasNodeType
               && DefaultValue == other.DefaultValue
               && GodotModelEquality.SequenceEqual(GroupingInfos, other.GroupingInfos)
               && GodotModelEquality.EqualsNullable(PropertyInfo, other.PropertyInfo)
               && SourcePath == other.SourcePath
               && SourceStartLine == other.SourceStartLine;

        public override bool Equals(object? obj)
            => obj is GodotScriptMemberData other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, IsIgnoredMember);
            hash = GodotModelEquality.Combine(hash, IsStatic);
            hash = GodotModelEquality.Combine(hash, IsIndexer);
            hash = GodotModelEquality.Combine(hash, HasExplicitInterfaceImplementation);
            hash = GodotModelEquality.Combine(hash, SymbolIsReadOnly);
            hash = GodotModelEquality.Combine(hash, SymbolIsWriteOnly);
            hash = GodotModelEquality.Combine(hash, HasSetter);
            hash = GodotModelEquality.Combine(hash, SetterIsInitOnly);
            hash = GodotModelEquality.Combine(hash, IsExport);
            hash = GodotModelEquality.Combine(hash, IsExportToolButton);
            hash = GodotModelEquality.CombineNullable(hash, MarshalType);
            hash = GodotModelEquality.Combine(hash, Type);
            hash = GodotModelEquality.Combine(hash, IsRegistrationMember);
            hash = GodotModelEquality.Combine(hash, IsSerializationMember);
            hash = GodotModelEquality.Combine(hash, IsDefValMember);
            hash = GodotModelEquality.Combine(hash, HasNodeType);
            hash = GodotModelEquality.Combine(hash, DefaultValue);
            hash = GodotModelEquality.CombineSequence(hash, GroupingInfos);
            hash = GodotModelEquality.CombineNullable(hash, PropertyInfo);
            hash = GodotModelEquality.Combine(hash, SourcePath);
            hash = GodotModelEquality.Combine(hash, SourceStartLine);
            return hash;
        }
    }

    /// <summary>
    /// A <c>[Signal]</c> delegate of a Godot script class.
    /// </summary>
    internal readonly struct GodotScriptSignalData : IEquatable<GodotScriptSignalData>
    {
        public GodotScriptSignalData(string delegateName, string? name, string delegateFullName,
            string accessibilityKeyword, bool isClassSealed, bool hasInvokeData,
            ImmutableArray<GodotScriptParameter> parameters, bool hasReturn,
            GodotScriptTypeRef returnType, MarshalType returnMarshalType, MethodInfo info)
        {
            DelegateName = delegateName;
            Name = name;
            DelegateFullName = delegateFullName;
            AccessibilityKeyword = accessibilityKeyword;
            IsClassSealed = isClassSealed;
            HasInvokeData = hasInvokeData;
            Parameters = parameters;
            HasReturn = hasReturn;
            ReturnType = returnType;
            ReturnMarshalType = returnMarshalType;
            Info = info;
        }

        public string DelegateName { get; }

        /// <summary>The signal name (the delegate name without the <c>EventHandler</c> suffix).</summary>
        public string? Name { get; }

        public string DelegateFullName { get; }
        public string AccessibilityKeyword { get; }
        public bool IsClassSealed { get; }

        /// <summary>Whether the delegate signature is compatible with Godot.</summary>
        public bool HasInvokeData { get; }

        public ImmutableArray<GodotScriptParameter> Parameters { get; }
        public bool HasReturn { get; }
        public GodotScriptTypeRef ReturnType { get; }
        public MarshalType ReturnMarshalType { get; }
        public MethodInfo Info { get; }

        public int ParameterCount => Parameters.Length;

        public bool Equals(GodotScriptSignalData other)
            => DelegateName == other.DelegateName
               && Name == other.Name
               && DelegateFullName == other.DelegateFullName
               && AccessibilityKeyword == other.AccessibilityKeyword
               && IsClassSealed == other.IsClassSealed
               && HasInvokeData == other.HasInvokeData
               && GodotModelEquality.SequenceEqual(Parameters, other.Parameters)
               && HasReturn == other.HasReturn
               && ReturnType.Equals(other.ReturnType)
               && ReturnMarshalType == other.ReturnMarshalType
               && Info.Equals(other.Info);

        public override bool Equals(object? obj)
            => obj is GodotScriptSignalData other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, DelegateName);
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, DelegateFullName);
            hash = GodotModelEquality.Combine(hash, AccessibilityKeyword);
            hash = GodotModelEquality.Combine(hash, IsClassSealed);
            hash = GodotModelEquality.Combine(hash, HasInvokeData);
            hash = GodotModelEquality.CombineSequence(hash, Parameters);
            hash = GodotModelEquality.Combine(hash, HasReturn);
            hash = GodotModelEquality.Combine(hash, ReturnType);
            hash = GodotModelEquality.Combine(hash, (int)ReturnMarshalType);
            hash = GodotModelEquality.Combine(hash, Info);
            return hash;
        }
    }

    /// <summary>
    /// An exported non-nullable Godot type member, used by the export null-checks validation.
    /// </summary>
    internal readonly struct GodotScriptNullCheckMember : IEquatable<GodotScriptNullCheckMember>
    {
        public GodotScriptNullCheckMember(string name, bool isString, bool isStringName, bool isPackedArray,
            string? arrayElementFullName)
        {
            Name = name;
            IsString = isString;
            IsStringName = isStringName;
            IsPackedArray = isPackedArray;
            ArrayElementFullName = arrayElementFullName;
        }

        public string Name { get; }
        public bool IsString { get; }
        public bool IsStringName { get; }
        public bool IsPackedArray { get; }
        public string? ArrayElementFullName { get; }

        public bool Equals(GodotScriptNullCheckMember other)
            => Name == other.Name
               && IsString == other.IsString
               && IsStringName == other.IsStringName
               && IsPackedArray == other.IsPackedArray
               && ArrayElementFullName == other.ArrayElementFullName;

        public override bool Equals(object? obj)
            => obj is GodotScriptNullCheckMember other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, IsString);
            hash = GodotModelEquality.Combine(hash, IsStringName);
            hash = GodotModelEquality.Combine(hash, IsPackedArray);
            hash = GodotModelEquality.Combine(hash, ArrayElementFullName);
            return hash;
        }
    }

    /// <summary>
    /// A containing type of a nested Godot script class.
    /// </summary>
    internal readonly struct GodotScriptContainingType : IEquatable<GodotScriptContainingType>
    {
        public GodotScriptContainingType(string declarationKeyword, string minimalQualifiedName)
        {
            DeclarationKeyword = declarationKeyword;
            MinimalQualifiedName = minimalQualifiedName;
        }

        public string DeclarationKeyword { get; }
        public string MinimalQualifiedName { get; }

        public bool Equals(GodotScriptContainingType other)
            => DeclarationKeyword == other.DeclarationKeyword
               && MinimalQualifiedName == other.MinimalQualifiedName;

        public override bool Equals(object? obj)
            => obj is GodotScriptContainingType other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, DeclarationKeyword);
            hash = GodotModelEquality.Combine(hash, MinimalQualifiedName);
            return hash;
        }
    }

    /// <summary>
    /// One declaration of a Godot script class (the class may be declared multiple times as a
    /// partial type).
    /// </summary>
    internal readonly struct GodotScriptDeclarationInfo : IEquatable<GodotScriptDeclarationInfo>
    {
        public GodotScriptDeclarationInfo(string filePath, Location identifierLocation, bool isPartial,
            bool isNested, bool areAllOuterTypesPartial)
        {
            FilePath = filePath;
            IdentifierLocation = identifierLocation;
            IsPartial = isPartial;
            IsNested = isNested;
            AreAllOuterTypesPartial = areAllOuterTypesPartial;
        }

        public string FilePath { get; }
        public Location IdentifierLocation { get; }
        public bool IsPartial { get; }
        public bool IsNested { get; }
        public bool AreAllOuterTypesPartial { get; }

        public bool Equals(GodotScriptDeclarationInfo other)
            => FilePath == other.FilePath
               && Equals(IdentifierLocation, other.IdentifierLocation)
               && IsPartial == other.IsPartial
               && IsNested == other.IsNested
               && AreAllOuterTypesPartial == other.AreAllOuterTypesPartial;

        public override bool Equals(object? obj)
            => obj is GodotScriptDeclarationInfo other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, FilePath);
            hash = GodotModelEquality.Combine(hash, IdentifierLocation?.GetHashCode() ?? 0);
            hash = GodotModelEquality.Combine(hash, IsPartial);
            hash = GodotModelEquality.Combine(hash, IsNested);
            hash = GodotModelEquality.Combine(hash, AreAllOuterTypesPartial);
            return hash;
        }
    }

    /// <summary>
    /// Everything the source generators need to know about a Godot script class, extracted from
    /// the semantic model once. Contains no Roslyn symbols or compilations, so it is a value that
    /// the incremental pipeline can cache and compare.
    /// </summary>
    internal sealed class GodotScriptClassInfo : IEquatable<GodotScriptClassInfo>
    {
        public GodotScriptClassInfo(
            string simpleName,
            string hintNameBase,
            string classNamespace,
            string minimalQualifiedName,
            string fullyQualifiedNameIncludeGlobal,
            string baseTypeFullName,
            bool isSealed,
            bool isGenericType,
            int typeParameterCount,
            string assemblyAttrTypeName,
            bool isNode,
            bool isToolClass,
            string? trampolineBaseTypeFullName,
            ImmutableArray<GodotScriptContainingType> containingTypes,
            ImmutableArray<GodotScriptDeclarationInfo> declarations,
            ImmutableArray<GodotScriptMethodData> methods,
            ImmutableArray<GodotScriptMemberData> properties,
            ImmutableArray<GodotScriptMemberData> fields,
            ImmutableArray<GodotScriptSignalData> signals,
            ImmutableArray<GodotScriptNullCheckMember> nullCheckMembers,
            ImmutableArray<GodotScriptDiagnostic> diagnostics)
        {
            SimpleName = simpleName;
            HintNameBase = hintNameBase;
            ClassNamespace = classNamespace;
            MinimalQualifiedName = minimalQualifiedName;
            FullyQualifiedNameIncludeGlobal = fullyQualifiedNameIncludeGlobal;
            BaseTypeFullName = baseTypeFullName;
            IsSealed = isSealed;
            IsGenericType = isGenericType;
            TypeParameterCount = typeParameterCount;
            AssemblyAttrTypeName = assemblyAttrTypeName;
            IsNode = isNode;
            IsToolClass = isToolClass;
            TrampolineBaseTypeFullName = trampolineBaseTypeFullName;
            ContainingTypes = containingTypes;
            Declarations = declarations;
            Methods = methods;
            Properties = properties;
            Fields = fields;
            Signals = signals;
            NullCheckMembers = nullCheckMembers;
            Diagnostics = diagnostics;
        }

        /// <summary>The name of the class, without its containing types or namespace.</summary>
        public string SimpleName { get; }

        /// <summary>
        /// The fully qualified class name, sanitized so it can be used as a hint name suffix.
        /// </summary>
        public string HintNameBase { get; }

        /// <summary>The namespace of the class, empty when it's in the global namespace.</summary>
        public string ClassNamespace { get; }

        public bool HasNamespace => ClassNamespace.Length != 0;

        public string MinimalQualifiedName { get; }
        public string FullyQualifiedNameIncludeGlobal { get; }
        public string BaseTypeFullName { get; }
        public bool IsSealed { get; }
        public bool IsGenericType { get; }
        public int TypeParameterCount { get; }

        /// <summary>Type name used in the assembly script types attribute (generics omitted).</summary>
        public string AssemblyAttrTypeName { get; }

        public bool IsNode { get; }
        public bool IsToolClass { get; }

        /// <summary>Closest base type that declares the trampoline collector method, if any.</summary>
        public string? TrampolineBaseTypeFullName { get; }

        /// <summary>Containing types of a nested class, ordered from the outermost to the innermost.</summary>
        public ImmutableArray<GodotScriptContainingType> ContainingTypes { get; }

        public bool IsInnerClass => ContainingTypes.Length != 0;

        /// <summary>All class declarations of this type, in declaration order.</summary>
        public ImmutableArray<GodotScriptDeclarationInfo> Declarations { get; }

        public ImmutableArray<GodotScriptMethodData> Methods { get; }
        public ImmutableArray<GodotScriptMemberData> Properties { get; }
        public ImmutableArray<GodotScriptMemberData> Fields { get; }
        public ImmutableArray<GodotScriptSignalData> Signals { get; }
        public ImmutableArray<GodotScriptNullCheckMember> NullCheckMembers { get; }
        public ImmutableArray<GodotScriptDiagnostic> Diagnostics { get; }

        public bool Equals(GodotScriptClassInfo? other)
        {
            if (other is null)
                return false;

            return SimpleName == other.SimpleName
                   && HintNameBase == other.HintNameBase
                   && ClassNamespace == other.ClassNamespace
                   && MinimalQualifiedName == other.MinimalQualifiedName
                   && FullyQualifiedNameIncludeGlobal == other.FullyQualifiedNameIncludeGlobal
                   && BaseTypeFullName == other.BaseTypeFullName
                   && IsSealed == other.IsSealed
                   && IsGenericType == other.IsGenericType
                   && TypeParameterCount == other.TypeParameterCount
                   && AssemblyAttrTypeName == other.AssemblyAttrTypeName
                   && IsNode == other.IsNode
                   && IsToolClass == other.IsToolClass
                   && TrampolineBaseTypeFullName == other.TrampolineBaseTypeFullName
                   && GodotModelEquality.SequenceEqual(ContainingTypes, other.ContainingTypes)
                   && GodotModelEquality.SequenceEqual(Declarations, other.Declarations)
                   && GodotModelEquality.SequenceEqual(Methods, other.Methods)
                   && GodotModelEquality.SequenceEqual(Properties, other.Properties)
                   && GodotModelEquality.SequenceEqual(Fields, other.Fields)
                   && GodotModelEquality.SequenceEqual(Signals, other.Signals)
                   && GodotModelEquality.SequenceEqual(NullCheckMembers, other.NullCheckMembers)
                   && GodotModelEquality.SequenceEqual(Diagnostics, other.Diagnostics);
        }

        public override bool Equals(object? obj)
            => Equals(obj as GodotScriptClassInfo);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, SimpleName);
            hash = GodotModelEquality.Combine(hash, HintNameBase);
            hash = GodotModelEquality.Combine(hash, ClassNamespace);
            hash = GodotModelEquality.Combine(hash, MinimalQualifiedName);
            hash = GodotModelEquality.Combine(hash, FullyQualifiedNameIncludeGlobal);
            hash = GodotModelEquality.Combine(hash, BaseTypeFullName);
            hash = GodotModelEquality.Combine(hash, IsSealed);
            hash = GodotModelEquality.Combine(hash, IsGenericType);
            hash = GodotModelEquality.Combine(hash, TypeParameterCount);
            hash = GodotModelEquality.Combine(hash, AssemblyAttrTypeName);
            hash = GodotModelEquality.Combine(hash, IsNode);
            hash = GodotModelEquality.Combine(hash, IsToolClass);
            hash = GodotModelEquality.Combine(hash, TrampolineBaseTypeFullName);
            hash = GodotModelEquality.CombineSequence(hash, ContainingTypes);
            hash = GodotModelEquality.CombineSequence(hash, Declarations);
            hash = GodotModelEquality.CombineSequence(hash, Methods);
            hash = GodotModelEquality.CombineSequence(hash, Properties);
            hash = GodotModelEquality.CombineSequence(hash, Fields);
            hash = GodotModelEquality.CombineSequence(hash, Signals);
            hash = GodotModelEquality.CombineSequence(hash, NullCheckMembers);
            hash = GodotModelEquality.CombineSequence(hash, Diagnostics);
            return hash;
        }
    }
}
