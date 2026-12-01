namespace KeelMatrix.ParquetPrune;

/// <summary>Describes a completed physical column projection.</summary>
/// <param name="RowCount">Number of rows in the file.</param>
/// <param name="RowGroupCount">Number of preserved row groups.</param>
/// <param name="InputColumnCount">Number of input leaves.</param>
/// <param name="OutputColumnCount">Number of retained leaves.</param>
/// <param name="InputBytes">Complete input length in bytes.</param>
/// <param name="OutputBytes">Complete output length in bytes.</param>
public sealed record ParquetPruneResult(long RowCount, int RowGroupCount,
    int InputColumnCount, int OutputColumnCount, long InputBytes, long OutputBytes);
