using System;
using System.Collections.Immutable;

namespace Godot.SourceGenerators
{
    internal readonly struct MethodInfo : IEquatable<MethodInfo>
    {
        public MethodInfo(string name, PropertyInfo returnVal, MethodFlags flags,
            ImmutableArray<PropertyInfo> arguments,
            ImmutableArray<string?> defaultArguments)
        {
            Name = name;
            ReturnVal = returnVal;
            Flags = flags;
            Arguments = arguments;
            DefaultArguments = defaultArguments;
        }

        public string Name { get; }
        public PropertyInfo ReturnVal { get; }
        public MethodFlags Flags { get; }
        public ImmutableArray<PropertyInfo> Arguments { get; }
        public ImmutableArray<string?> DefaultArguments { get; }

        public bool Equals(MethodInfo other)
            => Name == other.Name
               && ReturnVal.Equals(other.ReturnVal)
               && Flags == other.Flags
               && GodotModelEquality.SequenceEqual(Arguments, other.Arguments)
               && GodotModelEquality.SequenceEqual(DefaultArguments, other.DefaultArguments);

        public override bool Equals(object? obj)
            => obj is MethodInfo other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            hash = GodotModelEquality.Combine(hash, Name);
            hash = GodotModelEquality.Combine(hash, ReturnVal);
            hash = GodotModelEquality.Combine(hash, (int)Flags);
            hash = GodotModelEquality.CombineSequence(hash, Arguments);
            hash = GodotModelEquality.CombineSequence(hash, DefaultArguments);
            return hash;
        }
    }
}
