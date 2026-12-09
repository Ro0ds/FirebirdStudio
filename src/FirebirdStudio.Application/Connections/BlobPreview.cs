namespace FirebirdStudio.Application.Connections;

public sealed record BlobPreview(string Content, bool IsTruncated);

public sealed record BlobCell(string ColumnName, Func<CancellationToken, Task<BlobPreview>> ReadAsync,
    Func<CancellationToken, Task<string>> ReadForExportAsync);
