
namespace SqlServerMcp.Sql;

internal static class ObjectModels
{
    internal const int FindObjectsScanLimit = 20_000;
}

internal sealed record FindObjectsFilter(
    string? Keyword, string[]? ObjectTypes, string[] ObjectTypeCodes, string? ModifiedSince,
    DateTimeOffset? Since, string SortBy, string Fingerprint);

internal sealed record DbObjectInfo(
    int ObjectId,
    string Schema,
    string Name,
    string Type,
    string TypeDesc,
    DateTime CreateDate,
    DateTime ModifyDate,
    string? Description);

internal sealed record ObjectResolutionCandidate(
    string Schema,
    string Name,
    string Type,
    string TypeDesc,
    int Score,
    double Similarity,
    string[] Reasons,
    string? PhysicalName,
    string ResolutionKind,
    string? Description);

internal sealed record StructureObjectResolution(
    DbObjectInfo Object,
    string RequestedSchema,
    string RequestedName,
    string? MappedName,
    bool ResolvedFromPrefix,
    bool UsedFallback);

internal sealed record DependencyEdge(
    int FromObjectId,
    string FromSchema,
    string FromName,
    string FromType,
    int ToObjectId,
    string ToSchema,
    string ToName,
    string ToType);

internal sealed record ObjectMatchRow(
    int ObjectId,
    string SchemaName,
    string ObjectName,
    string ObjectType,
    string ObjectTypeDesc,
    string? Description,
    string? ParentObject,
    DateTime CreateDate,
    DateTime ModifyDate,
    string? ColumnName,
    bool MatchedObjectName,
    bool MatchedSchemaName,
    bool MatchedDescription,
    bool MatchedColumnName,
    bool MatchedColumnDescription);
