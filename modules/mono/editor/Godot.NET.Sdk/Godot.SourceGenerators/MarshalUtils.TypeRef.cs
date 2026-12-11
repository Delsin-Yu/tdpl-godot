using System.Text;

namespace Godot.SourceGenerators
{
    /// <summary>
    /// Marshalling expression builders that work on a value snapshot of the type symbol
    /// (<see cref="GodotScriptTypeRef"/>) instead of the symbol itself, so the source generators
    /// can build their expressions from data that lives in the incremental pipeline.
    /// </summary>
    internal static partial class MarshalUtils
    {
        private const string VariantUtils = "global::Godot.NativeInterop.VariantUtils";

        private static StringBuilder AppendNativeVariantToManagedExprPostPart(this StringBuilder source)
            => source.Append(")");

        private static StringBuilder AppendManagedToNativeVariantExprPostPart(this StringBuilder source)
            => source.Append(")");

        private static StringBuilder AppendManagedToVariantExprPostPart(this StringBuilder source)
            => source.Append(")");

        private static StringBuilder AppendNativeVariantToManagedExprPrePart(this StringBuilder source,
            GodotScriptTypeRef type, MarshalType marshalType)
        {
            return marshalType switch
            {
                // We need a special case for GodotObjectOrDerived[], because it's not supported by VariantUtils.ConvertTo<T>
                MarshalType.GodotObjectOrDerivedArray =>
                    source.Append(VariantUtils, ".ConvertToSystemArrayOfGodotObject<",
                        type.ElementFullName!, ">("),
                MarshalType.AssetReference =>
                    source.Append(VariantUtils, ".ConvertToAssetReference<",
                        type.TypeArg0FullName!, ">("),
                MarshalType.SystemArrayOfAssetReference =>
                    source.Append(VariantUtils, ".ConvertToSystemArrayOfAssetReference<",
                        type.ElementTypeArg0FullName!, ">("),
                // We need a special case for generic Godot collections and GodotObjectOrDerived[], because VariantUtils.ConvertTo<T> is slower
                MarshalType.GodotGenericDictionary =>
                    source.Append(VariantUtils, ".ConvertToDictionary<",
                        type.TypeArg0FullName!, ", ",
                        type.TypeArg1FullName!, ">("),
                MarshalType.GodotGenericArray =>
                    source.Append(VariantUtils, ".ConvertToArray<",
                        type.TypeArg0FullName!, ">("),
                _ => source.Append(VariantUtils, ".ConvertTo<", type.FullName, ">("),
            };
        }

        public static StringBuilder AppendNativeVariantToManagedExpr(this StringBuilder source,
            (string firstPart, int secondPart, string thirdPart) inputExpr,
            GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .AppendNativeVariantToManagedExprPrePart(type, marshalType)
                .Append(inputExpr.firstPart).Append(inputExpr.secondPart).Append(inputExpr.thirdPart)
                .AppendNativeVariantToManagedExprPostPart();
        }

        public static StringBuilder AppendNativeVariantToManagedExpr(this StringBuilder source,
            string inputExpr, GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .AppendNativeVariantToManagedExprPrePart(type, marshalType)
                .Append(inputExpr)
                .AppendNativeVariantToManagedExprPostPart();
        }

        private static StringBuilder AppendManagedToNativeVariantExprPrePart(this StringBuilder source,
            GodotScriptTypeRef type, MarshalType marshalType)
        {
            return marshalType switch
            {
                // We need a special case for GodotObjectOrDerived[], because it's not supported by VariantUtils.CreateFrom<T>
                MarshalType.GodotObjectOrDerivedArray =>
                    source.Append(VariantUtils, ".CreateFromSystemArrayOfGodotObject("),
                MarshalType.AssetReference =>
                    source.Append(VariantUtils, ".CreateFromAssetReference("),
                MarshalType.SystemArrayOfAssetReference =>
                    source.Append(VariantUtils, ".CreateFromSystemArrayOfAssetReference("),
                // We need a special case for generic Godot collections and GodotObjectOrDerived[], because VariantUtils.CreateFrom<T> is slower
                MarshalType.GodotGenericDictionary =>
                    source.Append(VariantUtils, ".CreateFromDictionary("),
                MarshalType.GodotGenericArray =>
                    source.Append(VariantUtils, ".CreateFromArray("),
                _ => source.Append(VariantUtils, ".CreateFrom<", type.FullName, ">("),
            };
        }

        public static StringBuilder AppendManagedToNativeVariantExpr(this StringBuilder source,
            string inputExpr, GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .AppendManagedToNativeVariantExprPrePart(type, marshalType)
                .Append(inputExpr)
                .AppendManagedToNativeVariantExprPostPart();
        }

        private static StringBuilder AppendVariantToManagedExprPostPart(this StringBuilder source,
            GodotScriptTypeRef type, MarshalType marshalType)
        {
            return marshalType switch
            {
                // We need a special case for GodotObjectOrDerived[], because it's not supported by Variant.As<T>
                MarshalType.GodotObjectOrDerivedArray =>
                    source.Append(".AsGodotObjectArray<",
                        type.ElementFullName!, ">()"),
                MarshalType.AssetReference =>
                    source.Append(".AsAssetReference<",
                        type.TypeArg0FullName!, ">()"),
                MarshalType.SystemArrayOfAssetReference =>
                    source.Append(".AsAssetReferenceArray<",
                        type.ElementTypeArg0FullName!, ">()"),
                // We need a special case for generic Godot collections and GodotObjectOrDerived[], because Variant.As<T> is slower
                MarshalType.GodotGenericDictionary =>
                    source.Append(".AsGodotDictionary<",
                        type.TypeArg0FullName!, ", ",
                        type.TypeArg1FullName!, ">()"),
                MarshalType.GodotGenericArray =>
                    source.Append(".AsGodotArray<",
                        type.TypeArg0FullName!, ">()"),
                _ => source.Append(".As<", type.FullName, ">()")
            };
        }

        public static StringBuilder AppendVariantToManagedExpr(this StringBuilder source,
            (string firstPart, string secondPart) inputExpr, GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .Append(inputExpr.firstPart, inputExpr.secondPart)
                .AppendVariantToManagedExprPostPart(type, marshalType);
        }

        private static StringBuilder AppendManagedToVariantExprPrePart(this StringBuilder source,
            GodotScriptTypeRef type, MarshalType marshalType)
        {
            return marshalType switch
            {
                // We need a special case for GodotObjectOrDerived[], because it's not supported by Variant.From<T>
                MarshalType.GodotObjectOrDerivedArray =>
                    source.Append("global::Godot.Variant.CreateFrom("),
                MarshalType.AssetReference or MarshalType.SystemArrayOfAssetReference =>
                    source.Append("global::Godot.Variant.CreateFrom("),
                // We need a special case for generic Godot collections, because Variant.From<T> is slower
                MarshalType.GodotGenericDictionary or MarshalType.GodotGenericArray =>
                    source.Append("global::Godot.Variant.CreateFrom("),
                _ => source.Append("global::Godot.Variant.From<", type.FullName, ">(")
            };
        }

        public static StringBuilder AppendManagedToVariantExpr(this StringBuilder source,
            string inputExpr, GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .AppendManagedToVariantExprPrePart(type, marshalType)
                .Append(inputExpr)
                .AppendManagedToVariantExprPostPart();
        }

        public static StringBuilder AppendManagedToVariantExpr(this StringBuilder source,
            (string firstPart, string secondPart) inputExpr, GodotScriptTypeRef type, MarshalType marshalType)
        {
            return source
                .AppendManagedToVariantExprPrePart(type, marshalType)
                .Append(inputExpr.firstPart, inputExpr.secondPart)
                .AppendManagedToVariantExprPostPart();
        }
    }
}
