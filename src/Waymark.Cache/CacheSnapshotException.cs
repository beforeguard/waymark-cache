namespace Waymark.Cache;

/// <summary>Indicates that a snapshot cannot be recovered safely.</summary>
public sealed class CacheSnapshotException : IOException
{
    /// <summary>Initializes an exception with a description of the failure.</summary>
    public CacheSnapshotException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes an exception with an underlying cause.</summary>
    public CacheSnapshotException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
