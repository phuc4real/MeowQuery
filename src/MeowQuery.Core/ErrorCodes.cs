namespace MeowQuery.Core;

/// <summary>FR-9.2.</summary>
public static class ErrorCodes
{
    public const string Validation = "VALIDATION_ERROR";
    public const string ReadOnlyViolation = "READONLY_VIOLATION";
    public const string MaskingViolation = "MASKING_VIOLATION";
    public const string Timeout = "TIMEOUT";
    public const string SourceUnavailable = "SOURCE_UNAVAILABLE";
    public const string Execution = "EXECUTION_ERROR";
    public const string Internal = "INTERNAL_ERROR";
}
