namespace ERS_Intergration.Models
{
    public enum EmailStatus
    {
        Pending = 0,
        Sent = 1,
        Failed = 2,   // will be retried with backoff
        GaveUp = 3 ,   // hit MaxAttempts; reset to Pending from the UI to retry
                    Skipped = 4,   // invoice was skipped (e.g., cancelled)
            NoAddress = 5   // invoice has no email address yet; will be retried with backoff
    }

    /// <summary>
    /// One row per fiscalised invoice that must be emailed. Keyed by the same natural key as FiscalInvoices,
    /// so there is no foreign key to guess and the unique index makes enqueueing idempotent.
    /// </summary>
    public class EmailOutbox
    {
        public long Id { get; set; }

        public string SourceSystem { get; set; } = "";
        public string SourceReference { get; set; } = "";
        public FiscalDocType DocType { get; set; }

        public EmailStatus Status { get; set; } = EmailStatus.Pending;
        public int Attempts { get; set; }
        public DateTime NextAttemptAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? SentAt { get; set; }

        public string? ToAddress { get; set; }
        public string? LastError { get; set; }
        public string? MessageId { get; set; }
        public string? OverrideToAddress { get; set; }
        public uint Version { get; set; }   // Postgres xmin concurrency token
    }
}
