namespace KeelMatrix.ParquetPrune;

/// <summary>Identifies the reason for a controlled file admission failure.</summary>
public enum ParquetPruneError
{
    /// <summary>The file is malformed or contains contradictory declarations, such as an impossible distinct count.</summary>
    InvalidFile = 1,
    /// <summary>The file declares a feature outside the supported projection profile.</summary>
    UnsupportedProfile = 2,
    /// <summary>The operation exceeds a fixed resource limit.</summary>
    LimitExceeded = 3
}

/// <summary>A controlled refusal before the first write to the destination.</summary>
public sealed class ParquetPruneException : IOException
{
    /// <summary>Gets the reason for the refusal.</summary>
    public ParquetPruneError Error { get; }

    internal ParquetPruneException(ParquetPruneError error) : base(error switch
    {
        ParquetPruneError.LimitExceeded => "The file exceeds a projection limit.",
        ParquetPruneError.UnsupportedProfile => "The file uses an unsupported Parquet feature.",
        _ => "The Parquet file is malformed."
    }) => Error = error;

    internal static ParquetPruneException Limit() => new(ParquetPruneError.LimitExceeded);
    internal static ParquetPruneException Invalid() => new(ParquetPruneError.InvalidFile);
}
