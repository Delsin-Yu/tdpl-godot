using System;
using System.Collections.Generic;

namespace Godot.SourceGenerators
{
    internal readonly struct PropertyInfo : IEquatable<PropertyInfo>
    {
        public PropertyInfo(VariantType type, string name, PropertyHint hint,
            string? hintString, PropertyUsageFlags usage, bool exported)
            : this(type, name, hint, hintString, usage, className: null, exported) { }

        public PropertyInfo(VariantType type, string name, PropertyHint hint,
            string? hintString, PropertyUsageFlags usage, string? className, bool exported)
        {
            Type = type;
            Name = name;
            Hint = hint;
            HintString = hintString;
            Usage = usage;
            ClassName = className;
            Exported = exported;
        }

        public VariantType Type { get; }
        public string Name { get; }
        public PropertyHint Hint { get; }
        public string? HintString { get; }
        public PropertyUsageFlags Usage { get; }
        public string? ClassName { get; }
        public bool Exported { get; }

        public bool Equals(PropertyInfo other)
            => Type == other.Type
               && Name == other.Name
               && Hint == other.Hint
               && HintString == other.HintString
               && Usage == other.Usage
               && ClassName == other.ClassName
               && Exported == other.Exported;

        public override bool Equals(object? obj)
            => obj is PropertyInfo other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, (int)Type);
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, (int)Hint);
            hash = GodotModelEquality.Combine(hash, HintString);
            hash = GodotModelEquality.Combine(hash, (int)Usage);
            hash = GodotModelEquality.Combine(hash, ClassName);
            hash = GodotModelEquality.Combine(hash, Exported);
            return hash;
        }
    }
}
