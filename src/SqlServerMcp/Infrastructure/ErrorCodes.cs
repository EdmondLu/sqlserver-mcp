namespace SqlServerMcp.Infrastructure;

public static class ErrorCodes
{
    public const string ConfigNotFound = "CONFIG_NOT_FOUND";
    public const string ConfigInvalid = "CONFIG_INVALID";
    public const string LocalMissing = "LOCAL_MISSING";
    public const string CredentialNotFound = "CREDENTIAL_NOT_FOUND";
    public const string CredentialReadFailed = "CREDENTIAL_READ_FAILED";
    public const string SqlConnectionFailed = "SQL_CONNECTION_FAILED";
    public const string SqlTimeout = "SQL_TIMEOUT";
    public const string SqlLockTimeout = "SQL_LOCK_TIMEOUT";
    public const string TransactionOutcomeUnknown = "TRANSACTION_OUTCOME_UNKNOWN";
    public const string SqlGuardRejected = "SQL_GUARD_REJECTED";
    public const string DeploymentNotAllowed = "DEPLOYMENT_NOT_ALLOWED";
    public const string DeploymentGuardRejected = "DEPLOYMENT_GUARD_REJECTED";
    public const string SqlParseFailed = "SQL_PARSE_FAILED";
    public const string SqlInvalidObject = "SQL_INVALID_OBJECT";
    public const string SqlInvalidColumn = "SQL_INVALID_COLUMN";
    public const string SqlRemotePrepareFailed = "SQL_REMOTE_PREPARE_FAILED";
    public const string SqlAmbiguousColumn = "SQL_AMBIGUOUS_COLUMN";
    public const string SqlAggregateUsageError = "SQL_AGGREGATE_USAGE_ERROR";
    public const string SqlOrderedAggregateConflict = "SQL_ORDERED_AGGREGATE_CONFLICT";
    public const string SqlStringAggOverflow = "SQL_STRING_AGG_OVERFLOW";
    public const string SqlDeadlockVictim = "SQL_DEADLOCK_VICTIM";
    public const string SqlInvalidType = "SQL_INVALID_TYPE";
    public const string SqlParameterMismatch = "SQL_PARAMETER_MISMATCH";
    public const string SqlSyntaxError = "SQL_SYNTAX_ERROR";
    public const string SqlInvalidJson = "SQL_INVALID_JSON";
    public const string SqlTypeConversionError = "SQL_TYPE_CONVERSION_ERROR";
    public const string SqlCollationConflict = "SQL_COLLATION_CONFLICT";
    public const string SqlLinkedServerError = "SQL_LINKED_SERVER_ERROR";
    public const string SqlFunctionExecutionRestricted = "SQL_FUNCTION_EXECUTION_RESTRICTED";
    public const string QueryStoreUnavailable = "QUERY_STORE_UNAVAILABLE";
    public const string QueryStorePermissionRequired = "QUERY_STORE_PERMISSION_REQUIRED";
    public const string ObjectNotFound = "OBJECT_NOT_FOUND";
    public const string ColumnNotFound = "COLUMN_NOT_FOUND";
    public const string ModuleDefinitionNotAvailable = "MODULE_DEFINITION_NOT_AVAILABLE";
    public const string ViewDefinitionPermissionRequired = "VIEW_DEFINITION_PERMISSION_REQUIRED";
    public const string ShowplanPermissionRequired = "SHOWPLAN_PERMISSION_REQUIRED";
    public const string SqlServerPermissionRequired = "SQL_SERVER_PERMISSION_REQUIRED";
    public const string ResultTooLarge = "RESULT_TOO_LARGE";
    public const string LobShapeInvalid = "LOB_SHAPE_INVALID";
    public const string LobCursorExpired = "LOB_CURSOR_EXPIRED";
    public const string PayloadInvalid = "PAYLOAD_INVALID";
    public const string PayloadInvariantFailed = "PAYLOAD_INVARIANT_FAILED";
    public const string UnknownError = "UNKNOWN_ERROR";
}
