using System.ComponentModel.DataAnnotations;

namespace ERS_Intergration.Models
{
    /// <summary>Small key/value table: pause switches and worker heartbeats.</summary>
    public class AppSetting
    {
        [Key]
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>Every manual action taken from the admin UI.</summary>
    public class AuditLog
    {
        public long Id { get; set; }
        public DateTime At { get; set; } = DateTime.UtcNow;
        public string Actor { get; set; } = "";
        public string Action { get; set; } = "";
        public string Target { get; set; } = "";
        public string? Details { get; set; }
    }
}

namespace ERS_Intergration.Models.Dtos
{
    public class InvoiceFilter
    {
        public string? Status { get; set; }      // FiscalStatus name
        public string? DocType { get; set; }     // FiscalDocType name
        public string? Q { get; set; }           // doc number, reference, SDC number, request id, customer name
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 25;
    }

    public class EmailFilter
    {
        public string? Status { get; set; }      // EmailStatus name
        public string? Q { get; set; }           // doc number, reference, address, customer name
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 25;
    }

    public record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

    public record InvoiceDto(
        long Id, string SourceSystem, string SourceReference, int? SapDocNum, string DocType, string Status,
        int Attempts, string? ErrorCode, string? ErrorMessage, DateTime? NextAttemptAt,
        string? SdcInvoiceNumber, DateTimeOffset? SdcDateTime, decimal? TotalAmount,
        DateTime CreatedAt, DateTime UpdatedAt, string? CustomerName,
        long? EmailId, string? EmailStatus,
        bool CanRetry, bool CanSkip, bool CanRecheck, string? Hint,
        // detail only
        string? RequestId = null, string? RequestJson = null, string? ResponseJson = null, string? Journal = null,
        string? VerificationUrl = null, string? VerificationQrCode = null, string? InvoiceCounter = null, decimal? TotalTax = null);

    public record EmailDto(
        long Id, string SourceReference, int? SapDocNum, string? CustomerName, string Status, int Attempts,
        DateTime NextAttemptAt, DateTime CreatedAt, DateTime? SentAt,
        string? ToAddress, string? OverrideToAddress, string? SapEmail,
        string? LastError, string? MessageId, decimal? TotalAmount, DateTimeOffset? SdcDateTime,
        bool CanResend, string? Hint);

    public record AuditDto(long Id, DateTime At, string Actor, string Action, string Target, string? Details);

    public record WorkerDto(string State, DateTime? LastSeenUtc, bool Paused, string Message);

    public record DashboardDto(
        DateTime ServerTimeUtc,
        Dictionary<string, int> Invoices, Dictionary<string, int> Emails,
        DateTime? OldestQueuedAt, DateTime? OldestPendingAt, DateTimeOffset? LastSignedAt, int SignedLast24h,
        WorkerDto AutoPush, WorkerDto Email,
        bool EmailTestMode, string? EmailRedirectTo, string? StartFromDate, int AutoPushTestLimit, int EmailTestLimit);

    public record SkipRequest(string? Reason);
    public record ResendRequest(string? ToAddress, bool ClearOverride = false, bool ConfirmSent = false);
    public record BulkResendRequest(List<long>? Ids);
    public record ControlsRequest(bool? AutoPushPaused, bool? EmailPaused);
    public record LoginRequest(string? Username, string? Password);

    public record OpResult(int Status, string Message, object? Data = null)
    {
        public static OpResult Ok(string m, object? d = null) => new(200, m, d);
        public static OpResult Bad(string m) => new(400, m);
        public static OpResult NotFound(string m) => new(404, m);
        public static OpResult Conflict(string m) => new(409, m);
    }
}
