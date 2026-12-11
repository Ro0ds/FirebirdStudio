namespace FirebirdStudio.Application.Connections;

public sealed record TableRecordKey(IReadOnlyList<string> Columns, IReadOnlyList<object?> Values);

public sealed record TableRecordField(string Name, string DataType, bool Nullable, string? Value);

public sealed record TableRecord(TableRecordKey Key, IReadOnlyList<TableRecordField> Fields);
