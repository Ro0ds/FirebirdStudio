using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Application.Connections;

public sealed record DatabaseSchemaSnapshot(IReadOnlyList<SchemaRelation> Relations)
{
    public IReadOnlyList<SchemaCatalogObject> OtherObjects { get; init; } = [];
    public bool SupportsColumnNullabilityDdl { get; init; }
    public bool SupportsSequenceOptionsDdl { get; init; }
    public IReadOnlySet<SchemaDependency> ExternalPrerequisites { get; init; } = new HashSet<SchemaDependency>();
}

public sealed record SchemaCatalogObject(SchemaObject Kind, string Name, string Definition)
{
    public string? CreateSql { get; init; }
    public string? CatalogSignature { get; init; }
    public IReadOnlyList<SchemaDependency> Dependencies { get; init; } = [];
    public int? InputCount { get; init; }
    public int? RequiredInputCount { get; init; }
    public long? GeneratorStart { get; init; }
    public int? GeneratorIncrement { get; init; }
}

public sealed record SchemaRelation(string Name, bool IsView, int RelationType, string? ViewSource,
    IReadOnlyList<SchemaColumn> Columns, IReadOnlyList<SchemaConstraint> Constraints, IReadOnlyList<string> Dependencies)
{
    public IReadOnlyList<string> RequiredProcedures { get; init; } = [];
}

public sealed record SchemaColumn(string Name, string Definition, string CatalogSignature, bool CanGenerate, bool RequiresValue)
{
    public bool ColumnNotNull { get; init; }
}

public sealed record SchemaConstraint(string Name, string Type, IReadOnlyList<string> Columns, string? ReferenceTable,
    IReadOnlyList<string> ReferenceColumns, string? UpdateRule, string? DeleteRule, string? CheckSource)
{
    public string? IndexName { get; init; }
    public bool IndexDescending { get; init; }
}
