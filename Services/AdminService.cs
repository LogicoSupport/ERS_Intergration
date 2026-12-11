using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using ERS_Intergration.Models.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ERS_Intergration.Services
{
    public class AdminService
    {
        private const string Sys = "EMA";
        private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

        private readonly FiscalDbContext _db;
        private readonly SapDbContext _sap;
        private readonly FiscalisationService _fiscal;
        private readonly RuntimeSettings _rt;
        private readonly AutoPushOptions _autoPush;
        private readonly EmailOptions _email;
        private readonly ILogger<AdminService> _log;

        public AdminService(FiscalDbContext db, SapDbContext sap, FiscalisationService fiscal, RuntimeSettings rt,
                            IOptions<AutoPushOptions> autoPush, IOptions<EmailOptions> email, ILogger<AdminService> log)
        {
            _db = db; _sap = sap; _fiscal = fiscal; _rt = rt;
            _autoPush = autoPush.Value; _email = email.Value; _log = log;
        }

        // ---------------------------------------------------------------- helpers

        private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

        private static DateTime Utc(DateTime d) => d.Kind switch
        {
            DateTimeKind.Utc => d,
            DateTimeKind.Local => d.ToUniversalTime(),
            _ => DateTime.SpecifyKind(d, DateTimeKind.Utc)
        };

        private async Task AuditAsync(string actor, string action, string target, object? details, CancellationToken ct)
        {
            try
            {
                _db.AuditLog.Add(new AuditLog
                {
                    At = DateTime.UtcNow,
                    Actor = Trunc(actor, 100),
                    Action = action,
                    Target = Trunc(target, 120),
                    Details = details is null ? null : JsonSerializer.Serialize(details, Json)
                });
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not write audit log for {Action} {Target}", action, target);
                _db.ChangeTracker.Clear();
            }
        }

        private static (bool Retry, bool Skip, bool Recheck, string? Hint) Actions(FiscalInvoice f)
        {
            var ema = f.SourceSystem == Sys && f.DocType == FiscalDocType.NormalSale;
            // The SDC has a record but we could not read it: it may be signed, so never resend or skip it
            var unreadable = f.Status == FiscalStatus.NeedsReview && !string.IsNullOrEmpty(f.ResponseJson);
            var editable = ema && !unreadable;

            var retry = editable && (f.Status == FiscalStatus.Failed || f.Status == FiscalStatus.NeedsReview);
            var skip = editable && (f.Status == FiscalStatus.Queued || f.Status == FiscalStatus.Failed || f.Status == FiscalStatus.NeedsReview);
            var recheck = f.Status == FiscalStatus.Pending;

            string? hint = f.Status switch
            {
                FiscalStatus.Pending => "Waiting for the SDC to confirm. It may already be signed, so never resend. The recovery worker checks it automatically; you can also re-check now.",
                FiscalStatus.NeedsReview when unreadable => "The SDC has a record of this invoice but its response could not be read. It may be signed. Check it manually and do not resend.",
                FiscalStatus.NeedsReview => "Auto-push gave up on this invoice. Read the error, fix the cause (for example SAP data or a missing tax label), then retry.",
                FiscalStatus.Failed => "The SDC refused it or never received it. It retries automatically with backoff, or you can retry now.",
                FiscalStatus.Queued => "Waiting for its settle delay or its turn to be sent.",
                FiscalStatus.Skipped => f.ErrorCode == "MANUAL_SKIP" ? "Skipped manually. Nothing was fiscalised." : "Cancelled in SAP before it was sent. Nothing was fiscalised.",
                _ => null
            };
            if (!ema && (f.Status == FiscalStatus.Failed || f.Status == FiscalStatus.NeedsReview))
                hint = "This is not an EMA normal sale, so it is not managed by auto-push and cannot be retried from here.";
            return (retry, skip, recheck, hint);
        }

        // ---------------------------------------------------------------- dashboard

        private static WorkerDto Worker(string? heartbeat, bool paused, int intervalSeconds)
        {
            DateTime? seen = null;
            if (DateTime.TryParse(heartbeat, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d))
                seen = d.ToUniversalTime();

            if (seen is null)
                return new("off", null, paused, "Not running. It is disabled in the settings, or has never started.");

            var age = DateTime.UtcNow - seen.Value;
            if (age > TimeSpan.FromSeconds(Math.Max(120, intervalSeconds * 4)))
                return new("stalled", seen, paused, $"No heartbeat for {(int)age.TotalMinutes} min. It may be stuck (for example waiting on the SDC) or the API is down.");
            if (paused)
                return new("paused", seen, true, "Paused from the admin UI.");
            return new("running", seen, false, "Running.");
        }

        public async Task<DashboardDto> GetDashboardAsync(CancellationToken ct)
        {
            var inv = await _db.FiscalInvoices.AsNoTracking().GroupBy(x => x.Status)
                .Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
            var mail = await _db.EmailOutbox.AsNoTracking().GroupBy(x => x.Status)
                .Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);

            var invoices = Enum.GetValues<FiscalStatus>()
                .ToDictionary(s => s.ToString(), s => inv.FirstOrDefault(x => x.Key == s)?.N ?? 0);
            var emails = Enum.GetValues<EmailStatus>()
                .ToDictionary(s => s.ToString(), s => mail.FirstOrDefault(x => x.Key == s)?.N ?? 0);

            var oldestQueued = await _db.FiscalInvoices.AsNoTracking().Where(x => x.Status == FiscalStatus.Queued)
                .MinAsync(x => (DateTime?)x.UpdatedAt, ct);
            var oldestPending = await _db.FiscalInvoices.AsNoTracking().Where(x => x.Status == FiscalStatus.Pending)
                .MinAsync(x => (DateTime?)x.UpdatedAt, ct);
            var lastSigned = await _db.FiscalInvoices.AsNoTracking().Where(x => x.Status == FiscalStatus.Signed)
                .MaxAsync(x => (DateTimeOffset?)x.SdcDateTime, ct);
            var since = DateTimeOffset.UtcNow.AddHours(-24);
            var signed24 = await _db.FiscalInvoices.AsNoTracking()
                .CountAsync(x => x.Status == FiscalStatus.Signed && x.SdcDateTime >= since, ct);

            var s = await _rt.GetAllAsync(ct);
            string? Get(string k) => s.TryGetValue(k, out var v) ? v : null;
            bool IsTrue(string k) => string.Equals(Get(k), "true", StringComparison.OrdinalIgnoreCase);

            return new DashboardDto(
                DateTime.UtcNow, invoices, emails, oldestQueued, oldestPending, lastSigned, signed24,
                Worker(Get(RuntimeSettings.Heartbeat("autopush")), IsTrue(RuntimeSettings.AutoPushPaused), _autoPush.IntervalSeconds),
                Worker(Get(RuntimeSettings.Heartbeat("email")), IsTrue(RuntimeSettings.EmailPaused), _email.IntervalSeconds),
                !string.IsNullOrWhiteSpace(_email.RedirectAllTo), _email.RedirectAllTo,
                _autoPush.StartFromDate?.ToString("yyyy-MM-dd"), _autoPush.TestLimit, _email.TestLimit);
        }

        public async Task<OpResult> SetControlsAsync(ControlsRequest r, string actor, CancellationToken ct)
        {
            if (r.AutoPushPaused is null && r.EmailPaused is null) return OpResult.Bad("Nothing to change.");
            if (r.AutoPushPaused is bool a) await _rt.SetAsync(RuntimeSettings.AutoPushPaused, a ? "true" : "false", ct);
            if (r.EmailPaused is bool e) await _rt.SetAsync(RuntimeSettings.EmailPaused, e ? "true" : "false", ct);
            await AuditAsync(actor, "controls.set", "workers", r, ct);
            return OpResult.Ok("Saved. Workers pick this up on their next sweep.");
        }

        // ---------------------------------------------------------------- invoices

        public async Task<PagedResult<InvoiceDto>> ListInvoicesAsync(InvoiceFilter f, CancellationToken ct)
        {
            var page = Math.Max(1, f.Page);
            var size = Math.Clamp(f.PageSize, 1, 100);
            IQueryable<FiscalInvoice> q = _db.FiscalInvoices.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(f.Status) && Enum.TryParse<FiscalStatus>(f.Status, true, out var st))
                q = q.Where(x => x.Status == st);
            if (!string.IsNullOrWhiteSpace(f.DocType) && Enum.TryParse<FiscalDocType>(f.DocType, true, out var dt))
                q = q.Where(x => x.DocType == dt);
            if (f.From.HasValue) { var from = Utc(f.From.Value); q = q.Where(x => x.CreatedAt >= from); }
            if (f.To.HasValue) { var to = Utc(f.To.Value); q = q.Where(x => x.CreatedAt <= to); }

            if (!string.IsNullOrWhiteSpace(f.Q))
            {
                var s = f.Q.Trim();
                var like = $"%{s}%";
                int.TryParse(s, out var num);
                var nameRefs = new List<string>();
                if (s.Length >= 3)
                    nameRefs = (await _sap.Oinv.AsNoTracking()
                        .Where(i => i.CardName != null && i.CardName.Contains(s))
                        .OrderByDescending(i => i.DocEntry).Take(300)
                        .Select(i => i.DocEntry).ToListAsync(ct)).Select(d => d.ToString()).ToList();

                q = q.Where(x => EF.Functions.ILike(x.SourceReference, like)
                              || EF.Functions.ILike(x.RequestId, like)
                              || (x.SdcInvoiceNumber != null && EF.Functions.ILike(x.SdcInvoiceNumber, like))
                              || (num > 0 && x.SapDocNum == num)
                              || nameRefs.Contains(x.SourceReference));
            }

            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(x => x.UpdatedAt).Skip((page - 1) * size).Take(size).ToListAsync(ct);
            return new PagedResult<InvoiceDto>(await ToInvoiceDtosAsync(rows, ct), total, page, size);
        }

        public async Task<InvoiceDto?> GetInvoiceAsync(long id, CancellationToken ct)
        {
            var f = await _db.FiscalInvoices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (f is null) return null;
            var dto = (await ToInvoiceDtosAsync(new List<FiscalInvoice> { f }, ct))[0];
            return dto with
            {
                RequestId = f.RequestId, RequestJson = f.RequestJson, ResponseJson = f.ResponseJson,
                Journal = f.Journal, VerificationUrl = f.VerificationUrl, VerificationQrCode = f.VerificationQrCode,
                InvoiceCounter = f.InvoiceCounter, TotalTax = f.TotalTax
            };
        }

        private async Task<List<InvoiceDto>> ToInvoiceDtosAsync(List<FiscalInvoice> rows, CancellationToken ct)
        {
            var emaRefs = rows.Where(r => r.SourceSystem == Sys).Select(r => r.SourceReference).Distinct().ToList();
            var entries = emaRefs.Where(r => int.TryParse(r, out _)).Select(r => int.Parse(r)).ToList();

            var names = new Dictionary<int, string?>();
            if (entries.Count > 0)
                foreach (var n in await _sap.Oinv.AsNoTracking().Where(i => entries.Contains(i.DocEntry))
                             .Select(i => new { i.DocEntry, i.CardName }).ToListAsync(ct))
                    names[n.DocEntry] = n.CardName;

            var mails = new Dictionary<string, (long Id, EmailStatus Status)>();
            if (emaRefs.Count > 0)
                foreach (var m in await _db.EmailOutbox.AsNoTracking()
                             .Where(e => e.SourceSystem == Sys && e.DocType == FiscalDocType.NormalSale && emaRefs.Contains(e.SourceReference))
                             .Select(e => new { e.SourceReference, e.Id, e.Status }).ToListAsync(ct))
                    mails[m.SourceReference] = (m.Id, m.Status);

            return rows.Select(f =>
            {
                string? customer = null;
                if (f.SourceSystem == Sys && int.TryParse(f.SourceReference, out var de)) names.TryGetValue(de, out customer);
                long? emailId = null; string? emailStatus = null;
                if (f.SourceSystem == Sys && f.DocType == FiscalDocType.NormalSale && mails.TryGetValue(f.SourceReference, out var m))
                { emailId = m.Id; emailStatus = m.Status.ToString(); }
                var a = Actions(f);
                return new InvoiceDto(
                    f.Id, f.SourceSystem, f.SourceReference, f.SapDocNum, f.DocType.ToString(), f.Status.ToString(),
                    f.Attempts, f.ErrorCode, f.ErrorMessage, f.NextAttemptAt,
                    f.SdcInvoiceNumber, f.SdcDateTime, f.TotalAmount, f.CreatedAt, f.UpdatedAt, customer,
                    emailId, emailStatus, a.Retry, a.Skip, a.Recheck, a.Hint);
            }).ToList();
        }

        public async Task<OpResult> RetryInvoiceAsync(long id, string actor, CancellationToken ct)
        {
            var f = await _db.FiscalInvoices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (f is null) return OpResult.NotFound("Invoice not found.");
            var a = Actions(f);
            if (!a.Retry) return OpResult.Conflict(a.Hint ?? "This invoice cannot be retried from its current state.");

            var before = new { f.Status, f.Attempts, f.ErrorCode, f.ErrorMessage };
            f.Status = FiscalStatus.Queued;
            f.Attempts = 0;
            f.ErrorCode = null;
            f.NextAttemptAt = DateTime.UtcNow;
            f.UpdatedAt = DateTime.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return OpResult.Conflict("The invoice changed while you were working. Refresh and try again."); }

            await AuditAsync(actor, "invoice.retry", $"invoice:{id}", before, ct);
            var paused = await _rt.IsTrueAsync(RuntimeSettings.AutoPushPaused, ct);
            return OpResult.Ok(paused
                ? "Queued, but auto-push is paused, so it will be sent once you resume it."
                : "Queued. Auto-push will send it on its next sweep.");
        }

        public async Task<OpResult> SkipInvoiceAsync(long id, string? reason, string actor, CancellationToken ct)
        {
            reason = (reason ?? "").Trim();
            if (reason.Length < 3) return OpResult.Bad("Please give a reason (at least 3 characters).");

            var f = await _db.FiscalInvoices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (f is null) return OpResult.NotFound("Invoice not found.");
            var a = Actions(f);
            if (!a.Skip) return OpResult.Conflict(a.Hint ?? "This invoice cannot be skipped from its current state.");

            var before = new { f.Status, f.Attempts, f.ErrorCode, f.ErrorMessage };
            f.Status = FiscalStatus.Skipped;
            f.ErrorCode = "MANUAL_SKIP";
            f.ErrorMessage = Trunc("Skipped by " + actor + ": " + reason, 1000);
            f.NextAttemptAt = null;
            f.UpdatedAt = DateTime.UtcNow;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return OpResult.Conflict("The invoice changed while you were working. Refresh and try again."); }

            await AuditAsync(actor, "invoice.skip", $"invoice:{id}", new { before, reason }, ct);
            return OpResult.Ok("Skipped. It will not be sent to the SDC.");
        }

        public async Task<OpResult> RecheckInvoiceAsync(long id, string actor, CancellationToken ct)
        {
            var (row, outcome) = await _fiscal.RecoverOneAsync(id, ct);
            switch (outcome)
            {
                case "NotPending": return OpResult.Conflict("Only invoices in Pending can be re-checked.");
                case "Unavailable": return OpResult.Conflict("The SDC could not be reached. Try again in a minute.");
                case "Conflict": return OpResult.Conflict("The invoice changed while checking. Refresh and try again.");
            }
            await AuditAsync(actor, "invoice.recheck", $"invoice:{id}", new { outcome }, ct);
            return outcome switch
            {
                "Signed" => OpResult.Ok("The SDC had signed it. The result is now stored.", row?.Id),
                "Failed" => OpResult.Ok("The SDC has no record of it. It is queued to be sent again."),
                "NeedsReview" => OpResult.Ok("The SDC has a record but the response could not be read. Check it manually."),
                _ => OpResult.Ok("Checked: " + outcome)
            };
        }

        // ---------------------------------------------------------------- emails

        public async Task<PagedResult<EmailDto>> ListEmailsAsync(EmailFilter f, CancellationToken ct)
        {
            var page = Math.Max(1, f.Page);
            var size = Math.Clamp(f.PageSize, 1, 100);
            IQueryable<EmailOutbox> q = _db.EmailOutbox.AsNoTracking().Where(e => e.SourceSystem == Sys);

            if (!string.IsNullOrWhiteSpace(f.Status) && Enum.TryParse<EmailStatus>(f.Status, true, out var st))
                q = q.Where(e => e.Status == st);

            if (!string.IsNullOrWhiteSpace(f.Q))
            {
                var s = f.Q.Trim();
                var like = $"%{s}%";
                int.TryParse(s, out var num);
                var nameRefs = new List<string>();
                if (s.Length >= 3)
                    nameRefs = (await _sap.Oinv.AsNoTracking()
                        .Where(i => i.CardName != null && i.CardName.Contains(s))
                        .OrderByDescending(i => i.DocEntry).Take(300)
                        .Select(i => i.DocEntry).ToListAsync(ct)).Select(d => d.ToString()).ToList();

                q = q.Where(e => EF.Functions.ILike(e.SourceReference, like)
                              || (e.ToAddress != null && EF.Functions.ILike(e.ToAddress, like))
                              || (e.OverrideToAddress != null && EF.Functions.ILike(e.OverrideToAddress, like))
                              || nameRefs.Contains(e.SourceReference)
                              || (num > 0 && _db.FiscalInvoices.Any(x => x.SourceSystem == e.SourceSystem
                                                                       && x.SourceReference == e.SourceReference
                                                                       && x.SapDocNum == num)));
            }

            var total = await q.CountAsync(ct);
            var rows = await q.OrderByDescending(e => e.CreatedAt).Skip((page - 1) * size).Take(size).ToListAsync(ct);
            return new PagedResult<EmailDto>(await ToEmailDtosAsync(rows, ct), total, page, size);
        }

        public async Task<EmailDto?> GetEmailAsync(long id, CancellationToken ct)
        {
            var e = await _db.EmailOutbox.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            return e is null ? null : (await ToEmailDtosAsync(new List<EmailOutbox> { e }, ct))[0];
        }

        private async Task<List<EmailDto>> ToEmailDtosAsync(List<EmailOutbox> rows, CancellationToken ct)
        {
            var refs = rows.Select(r => r.SourceReference).Distinct().ToList();
            var entries = refs.Where(r => int.TryParse(r, out _)).Select(r => int.Parse(r)).ToList();

            var invoices = new Dictionary<string, FiscalInvoice>();
            if (refs.Count > 0)
                foreach (var f in await _db.FiscalInvoices.AsNoTracking()
                             .Where(x => x.SourceSystem == Sys && x.DocType == FiscalDocType.NormalSale && refs.Contains(x.SourceReference))
                             .ToListAsync(ct))
                    invoices[f.SourceReference] = f;

            var sap = new Dictionary<int, (string? Name, string? Email)>();
            if (entries.Count > 0)
                foreach (var n in await _sap.Oinv.AsNoTracking().Where(i => entries.Contains(i.DocEntry))
                             .Select(i => new { i.DocEntry, i.CardName, i.Email }).ToListAsync(ct))
                    sap[n.DocEntry] = (n.CardName, n.Email);

            return rows.Select(e =>
            {
                invoices.TryGetValue(e.SourceReference, out var inv);
                (string? Name, string? Email) s = default;
                if (int.TryParse(e.SourceReference, out var de)) sap.TryGetValue(de, out s);

                var canResend = e.Status == EmailStatus.Sent || e.Status == EmailStatus.Failed
                             || e.Status == EmailStatus.GaveUp || e.Status == EmailStatus.NoAddress;
                string? hint = e.Status switch
                {
                    EmailStatus.NoAddress => "No email address in SAP. Enter one and send, or wait for MasterData to add it (SAP is re-checked every few hours).",
                    EmailStatus.GaveUp => $"Gave up after {e.Attempts} attempts. Check the error, then resend.",
                    EmailStatus.Failed => "Failed. It retries automatically with backoff, or you can resend now.",
                    EmailStatus.Skipped => "Not sent because the invoice was cancelled.",
                    EmailStatus.Pending => "Waiting to be sent.",
                    _ => null
                };
                return new EmailDto(
                    e.Id, e.SourceReference, inv?.SapDocNum, s.Name, e.Status.ToString(), e.Attempts,
                    e.NextAttemptAt, e.CreatedAt, e.SentAt, e.ToAddress, e.OverrideToAddress, s.Email,
                    e.LastError, e.MessageId, inv?.TotalAmount, inv?.SdcDateTime, canResend, hint);
            }).ToList();
        }

        public async Task<OpResult> ResendEmailAsync(long id, ResendRequest r, string actor, CancellationToken ct)
        {
            var e = await _db.EmailOutbox.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return OpResult.NotFound("Email not found.");
            if (e.Status == EmailStatus.Skipped)
                return OpResult.Conflict("This email was skipped because the invoice was cancelled. It should not be sent.");
            if (e.Status == EmailStatus.Sent && !r.ConfirmSent)
                return OpResult.Conflict($"This email was already sent to {e.ToAddress} on {e.SentAt:yyyy-MM-dd HH:mm} UTC. Confirm to send it again.");

            var newOverride = e.OverrideToAddress;
            if (r.ClearOverride) newOverride = null;
            else if (!string.IsNullOrWhiteSpace(r.ToAddress))
            {
                var list = EmailAddressParser.Parse(r.ToAddress);
                if (list.Count == 0) return OpResult.Bad("That is not a valid email address.");
                newOverride = Trunc(string.Join("; ", list), 500);
            }

            var before = new { e.Status, e.Attempts, e.ToAddress, e.OverrideToAddress, e.SentAt, e.LastError };
            e.OverrideToAddress = newOverride;
            e.Status = EmailStatus.Pending;
            e.Attempts = 0;
            e.NextAttemptAt = DateTime.UtcNow;
            e.LastError = null;
            e.SentAt = null;
            e.ToAddress = null;
            e.MessageId = null;
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return OpResult.Conflict("The email changed while you were working (it may have just been sent). Refresh and check."); }

            await AuditAsync(actor, "email.resend", $"email:{id}", new { before, newOverride }, ct);
            var paused = await _rt.IsTrueAsync(RuntimeSettings.EmailPaused, ct);
            return OpResult.Ok(paused
                ? "Queued, but the email worker is paused, so it will go out once you resume it."
                : "Queued. It will be sent on the next email sweep.");
        }

        public async Task<OpResult> ResendBulkAsync(List<long>? ids, string actor, CancellationToken ct)
        {
            if (ids is null || ids.Count == 0) return OpResult.Bad("No emails selected.");
            if (ids.Count > 200) return OpResult.Bad("Select at most 200 emails at a time.");
            var now = DateTime.UtcNow;

            // Bulk never touches Sent (avoids mass duplicates) or Skipped (cancelled invoices)
            var n = await _db.EmailOutbox
                .Where(e => ids.Contains(e.Id)
                         && (e.Status == EmailStatus.Failed || e.Status == EmailStatus.GaveUp || e.Status == EmailStatus.NoAddress))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, EmailStatus.Pending)
                    .SetProperty(e => e.Attempts, 0)
                    .SetProperty(e => e.NextAttemptAt, now)
                    .SetProperty(e => e.LastError, (string?)null), ct);

            await AuditAsync(actor, "email.resend-bulk", $"emails:{ids.Count}", new { requested = ids.Count, queued = n, ids }, ct);
            return OpResult.Ok($"{n} email(s) queued. Sent, skipped and already-pending emails were left alone.", n);
        }

        // ---------------------------------------------------------------- audit

        public async Task<PagedResult<AuditDto>> ListAuditAsync(int page, int pageSize, CancellationToken ct)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var total = await _db.AuditLog.CountAsync(ct);
            var rows = await _db.AuditLog.AsNoTracking().OrderByDescending(a => a.At)
                .Skip((page - 1) * pageSize).Take(pageSize)
                .Select(a => new AuditDto(a.Id, a.At, a.Actor, a.Action, a.Target, a.Details)).ToListAsync(ct);
            return new PagedResult<AuditDto>(rows, total, page, pageSize);
        }
    }
}
