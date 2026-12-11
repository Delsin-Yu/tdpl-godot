using System;
using System.Diagnostics.CodeAnalysis;
using Godot.NativeInterop;

#nullable enable

namespace Godot
{
    internal interface IAssetReference
    {
        string AssetUid { get; }
    }

    /// <summary>
    /// A lightweight, strongly-typed weak reference to a <see cref="Resource"/> stored as a UID string
    /// (<c>uid://...</c>). Exporting an <see cref="AssetReference{T}"/> allows dragging compatible
    /// resources in the Godot inspector without creating an <c>ext_resource</c> hard dependency,
    /// avoiding automatic preloading while automatically tracking renames and moves via UID.
    /// </summary>
    /// <typeparam name="T">The expected <see cref="Resource"/> type.</typeparam>
    public readonly struct AssetReference<T> : IAssetReference, IEquatable<AssetReference<T>> where T : Resource
    {
        private readonly string? _assetUid;

        private static godot_variant ToVariantFunc(scoped in AssetReference<T> from) =>
            VariantUtils.CreateFromString(from.AssetUid);

        private static AssetReference<T> FromVariantFunc(in godot_variant variant) =>
            new AssetReference<T>(VariantUtils.ConvertToString(variant));

        static AssetReference()
        {
            VariantUtils.GenericConversion<AssetReference<T>>.ToVariantCb = ToVariantFunc;
            VariantUtils.GenericConversion<AssetReference<T>>.FromVariantCb = FromVariantFunc;
        }

        /// <summary>
        /// An empty <see cref="AssetReference{T}"/>.
        /// </summary>
        [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Matches Godot generic helper API style.")]
        public static AssetReference<T> Empty => default;

        /// <summary>
        /// Constructs an <see cref="AssetReference{T}"/> from a resource UID string (e.g. <c>uid://...</c>).
        /// </summary>
        /// <param name="assetUid">The resource UID string.</param>
        public AssetReference(string? assetUid)
        {
            _assetUid = string.IsNullOrEmpty(assetUid) ? string.Empty : assetUid;
        }

        /// <summary>
        /// Constructs an <see cref="AssetReference{T}"/> by converting a resource path (e.g. <c>res://...</c>)
        /// into its UID string when available.
        /// </summary>
        /// <param name="assetPath">The resource path.</param>
        /// <returns>The constructed <see cref="AssetReference{T}"/>.</returns>
        [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory helper for converting a resource path to a typed AssetReference.")]
        public static AssetReference<T> FromPath(string? assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
            {
                return Empty;
            }
            return new AssetReference<T>(ResourceUid.PathToUid(assetPath));
        }

        /// <summary>
        /// The persisted resource UID string (<c>uid://...</c>), or an empty string if unset.
        /// </summary>
        public string AssetUid => _assetUid ?? string.Empty;

        /// <summary>
        /// The current resource path (<c>res://...</c>) dynamically resolved from <see cref="AssetUid"/>.
        /// Automatically reflects renames and moves in the project.
        /// </summary>
        public string AssetPath => IsEmpty ? string.Empty : ResourceUid.UidToPath(AssetUid);

        /// <summary>
        /// Returns <see langword="true"/> if this reference has no UID assigned.
        /// </summary>
        public bool IsEmpty => string.IsNullOrEmpty(_assetUid);

        /// <summary>
        /// Returns <see langword="true"/> if <see cref="AssetUid"/> resolves to an existing resource entry.
        /// </summary>
        public bool IsValid
        {
            get
            {
                if (IsEmpty)
                {
                    return false;
                }
                string uid = AssetUid;
                if (uid.StartsWith("uid://", StringComparison.Ordinal))
                {
                    long id = ResourceUid.TextToId(uid);
                    return id != ResourceUid.InvalidId && ResourceUid.HasId(id);
                }
                return ResourceLoader.Exists(uid);
            }
        }

        /// <summary>
        /// Synchronously loads the referenced resource.
        /// </summary>
        /// <param name="cacheMode">The caching mode to use when loading.</param>
        /// <returns>The loaded resource, or <see langword="null"/> if empty or incompatible.</returns>
        public T? Load(ResourceLoader.CacheMode cacheMode = ResourceLoader.CacheMode.Reuse)
        {
            return IsEmpty ? null : ResourceLoader.Load<T>(AssetUid, cacheMode: cacheMode);
        }

        /// <summary>
        /// Attempts to synchronously load the referenced resource.
        /// </summary>
        /// <param name="resource">When this method returns <see langword="true"/>, contains the loaded resource.</param>
        /// <param name="cacheMode">The caching mode to use when loading.</param>
        /// <returns><see langword="true"/> if the resource was loaded; otherwise <see langword="false"/>.</returns>
        public bool TryLoad([NotNullWhen(true)] out T? resource, ResourceLoader.CacheMode cacheMode = ResourceLoader.CacheMode.Reuse)
        {
            resource = Load(cacheMode);
            return resource is not null;
        }

        /// <summary>
        /// Requests background threaded loading of the referenced resource.
        /// </summary>
        /// <param name="useSubThreads">If <see langword="true"/>, multiple threads may be used to load the resource.</param>
        /// <param name="cacheMode">The caching mode to use when loading.</param>
        /// <returns><see cref="Error.Ok"/> if the request succeeded.</returns>
        public Error LoadThreadedRequest(bool useSubThreads = false, ResourceLoader.CacheMode cacheMode = ResourceLoader.CacheMode.Reuse)
        {
            return IsEmpty ? Error.InvalidParameter : ResourceLoader.LoadThreadedRequest(AssetUid, useSubThreads: useSubThreads, cacheMode: cacheMode);
        }

        /// <summary>
        /// Returns the threaded loading status of the referenced resource.
        /// </summary>
        /// <param name="progress">Optional array populated with loading progress (0.0 to 1.0).</param>
        /// <returns>The current <see cref="ResourceLoader.ThreadLoadStatus"/>.</returns>
        public ResourceLoader.ThreadLoadStatus LoadThreadedGetStatus(Godot.Collections.Array? progress = null)
        {
            return IsEmpty ? ResourceLoader.ThreadLoadStatus.InvalidResource : ResourceLoader.LoadThreadedGetStatus(AssetUid, progress);
        }

        /// <summary>
        /// Returns the resource loaded by a prior <see cref="LoadThreadedRequest"/> call.
        /// </summary>
        /// <returns>The loaded resource, or <see langword="null"/> if empty or incompatible.</returns>
        public T? LoadThreadedGet()
        {
            return IsEmpty ? null : ResourceLoader.LoadThreadedGet(AssetUid) as T;
        }

        /// <inheritdoc />
        public bool Equals(AssetReference<T> other) =>
            string.Equals(AssetUid, other.AssetUid, StringComparison.Ordinal);

        /// <inheritdoc />
        public override bool Equals([NotNullWhen(true)] object? obj) =>
            obj is AssetReference<T> other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() =>
            StringComparer.Ordinal.GetHashCode(AssetUid);

        /// <summary>
        /// Compares two <see cref="AssetReference{T}"/> instances for equality.
        /// </summary>
        public static bool operator ==(AssetReference<T> left, AssetReference<T> right) => left.Equals(right);

        /// <summary>
        /// Compares two <see cref="AssetReference{T}"/> instances for inequality.
        /// </summary>
        public static bool operator !=(AssetReference<T> left, AssetReference<T> right) => !left.Equals(right);

        /// <inheritdoc />
        public override string ToString() => AssetUid;
    }
}
