namespace Realms
{
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class PrimaryKeyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class IgnoredAttribute : Attribute
    {
    }

    public enum IndexType
    {
        None,
        General,
        FullText,
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class IndexedAttribute : Attribute
    {
        public IndexType Type { get; }

        public IndexedAttribute(IndexType type = IndexType.General)
        {
            Type = type;
        }
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class RequiredAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Class)]
    public sealed class MapToAttribute : Attribute
    {
        public string Mapping { get; }

        public MapToAttribute(string mapping)
        {
            Mapping = mapping;
        }
    }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class BacklinkAttribute : Attribute
    {
        public string Property { get; }

        public BacklinkAttribute(string property)
        {
            Property = property;
        }
    }

    [AttributeUsage(AttributeTargets.All)]
    public sealed class PreserveAttribute : Attribute
    {
        public bool AllMembers;
        public bool Conditional;

        public PreserveAttribute()
        {
        }

        public PreserveAttribute(bool allMembers, bool conditional)
        {
            AllMembers = allMembers;
            Conditional = conditional;
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ExplicitAttribute : Attribute
    {
    }
}

namespace Realms.Exceptions
{
    public class RealmException : Exception
    {
        public RealmException(string message)
            : base(message)
        {
        }

        public RealmException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    public class RealmInvalidObjectException : RealmException
    {
        public RealmInvalidObjectException(string message)
            : base(message)
        {
        }
    }

    public class RealmFileAccessErrorException : RealmException
    {
        public RealmFileAccessErrorException(string message)
            : base(message)
        {
        }
    }
}
