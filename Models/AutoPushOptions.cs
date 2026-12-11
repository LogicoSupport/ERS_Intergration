using MailKit.Security;

namespace ERS_Intergration.Models
{
    public class AutoPushOptions
    {
        public bool Enabled { get; set; }

        /// <summary>
        /// Invoices created before this date are never fiscalised or emailed.
        /// REQUIRED: if it is empty the worker refuses to start (fail closed).
        /// </summary>
        public DateTime? StartFromDate { get; set; }

        public int IntervalSeconds { get; set; } = 30;

        /// <summary>Wait this long after an invoice first appears before sending, so quick cashier cancellations are not fiscalised.</summary>
        public int SettleMinutes { get; set; } = 5;

        /// <summary>How many days back to look for invoices that have no fiscal row yet.</summary>
        public int LookbackDays { get; set; } = 3;

        /// <summary>How many days back to look for invoices cancelled in SAP after they were fiscalised.</summary>
        public int CancellationLookbackDays { get; set; } = 30;

        public int BatchSize { get; set; } = 50;
        public int MaxAttempts { get; set; } = 6;

        /// <summary>Stop the current sweep after this many SDC-side failures in a row (SDC probably down).</summary>
        public int MaxConsecutiveFailures { get; set; } = 5;
        public int TestLimit { get; set; } = 0;   // 0 = no limit
        public bool RefundsEnabled { get; set; } = false;
    }

    public class EmailOptions
    {
        public bool Enabled { get; set; }
        public int IntervalSeconds { get; set; } = 60;
        public int BatchSize { get; set; } = 20;
        public int MaxAttempts { get; set; } = 8;

        // Microsoft Graph (app-only, Mail.Send)
        public string TenantId { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
        /// <summary>Mailbox the invoices are sent from, e.g. invoices@yourcompany.co.sz</summary>
        public string SenderEmail { get; set; } = "";
        /// <summary>Keep a copy in the sender mailbox's Sent Items.</summary>
        public bool SaveToSentItems { get; set; } = true;

        /// <summary>Optional: every email is also blind-copied here (finance archive).</summary>
        public string? BccAddress { get; set; }

        /// <summary>TEST MODE: when set, every email goes only to this address instead of the customer.</summary>
        public string? RedirectAllTo { get; set; }

        public string CompanyName { get; set; } = "Logico Unlimited PTY LTD";
        public string? SupportEmail { get; set; }
        public string? LogoUrl { get; set; }
        public string AccentColor { get; set; } = "#12805c";
        public string CurrencySymbol { get; set; } = "E";
        public string TimeZoneId { get; set; } = "South Africa Standard Time";

        /// <summary>TEST MODE: max total emails ever queued. 0 = no limit.</summary>
        public int TestLimit { get; set; }

    }
}
