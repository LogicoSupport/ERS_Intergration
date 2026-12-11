using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Net.Mail;

namespace ERS_Intergration.Services
{
    public class InvoiceEmailService
    {
        private const string Sys = "EMA";
        private static readonly int[] BackoffMinutes = { 5, 30, 120, 360, 720, 1440 };

        private readonly FiscalDbContext _db;
        private readonly SapDbContext _sap;
        private readonly InvoiceEmailRenderer _renderer;
        private readonly GraphEmailSender _sender;
        private readonly AutoPushOptions _autoPush;
        private readonly EmailOptions _opt;
        private readonly ILogger<InvoiceEmailService> _log;

        public InvoiceEmailService(FiscalDbContext db, SapDbContext sap, InvoiceEmailRenderer renderer, GraphEmailSender sender,
                                   IOptions<AutoPushOptions> autoPush, IOptions<EmailOptions> opt, ILogger<InvoiceEmailService> log)
        {
            _db = db; _sap = sap; _renderer = renderer; _sender = sender;
            _autoPush = autoPush.Value; _opt = opt.Value; _log = log;
        }

        private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];
        private static DateTime Backoff(int attempts) =>
            DateTime.UtcNow.AddMinutes(BackoffMinutes[Math.Min(Math.Max(attempts, 1) - 1, BackoffMinutes.Length - 1)]);

        /// <summary>Every Signed sale or refund (EMA) on/after StartFromDate gets exactly one outbox row.</summary>
        public async Task<int> EnqueueSignedAsync(CancellationToken ct)
        {
            var start = new DateTimeOffset(_autoPush.StartFromDate!.Value.Date, TimeSpan.FromHours(2)).ToUniversalTime();

            var take = 200;
            if (_opt.TestLimit > 0)
            {
                var already = await _db.EmailOutbox.CountAsync(e => e.SourceSystem == Sys, ct);
                take = Math.Min(take, _opt.TestLimit - already);
                if (take <= 0) return 0;
            }

            var refs = await _db.FiscalInvoices.AsNoTracking()
                .Where(f => f.SourceSystem == Sys
                         && (f.DocType == FiscalDocType.NormalSale || f.DocType == FiscalDocType.NormalRefund)
                         && f.Status == FiscalStatus.Signed && f.SdcDateTime >= start
                         && !_db.EmailOutbox.Any(e => e.SourceSystem == f.SourceSystem
                                                   && e.SourceReference == f.SourceReference
                                                   && e.DocType == f.DocType))
                .OrderBy(f => f.SdcDateTime)
                .Take(take)
                .Select(f => new { f.SourceReference, f.DocType })
                .ToListAsync(ct);
            if (refs.Count == 0) return 0;

            var now = DateTime.UtcNow;
            foreach (var r in refs)
                _db.EmailOutbox.Add(new EmailOutbox
                {
                    SourceSystem = Sys,
                    SourceReference = r.SourceReference,
                    DocType = r.DocType,
                    Status = EmailStatus.Pending,
                    NextAttemptAt = now,
                    CreatedAt = now
                });

            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex)
            {
                _log.LogWarning(ex, "Email enqueue conflict; will retry next sweep");
                _db.ChangeTracker.Clear();
                return 0;
            }
            return refs.Count;
        }

        public async Task<(int Sent, int Failed)> SendDueAsync(CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            var due = await _db.EmailOutbox
                .Where(e => (e.Status == EmailStatus.Pending || e.Status == EmailStatus.Failed) && e.NextAttemptAt <= now)
                .OrderBy(e => e.NextAttemptAt)
                .Take(_opt.BatchSize)
                .ToListAsync(ct);

            int sent = 0, failed = 0;
            foreach (var e in due)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var sentOne = await SendOneAsync(e, ct);
                    if (sentOne) sent++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    e.Attempts++;
                    e.LastError = Trunc(ex.Message, 500);
                    e.Status = e.Attempts >= _opt.MaxAttempts ? EmailStatus.GaveUp : EmailStatus.Failed;
                    e.NextAttemptAt = Backoff(e.Attempts);
                    _log.LogWarning(ex, "Email for {Ref} failed (attempt {Attempt}/{Max})", e.SourceReference, e.Attempts, _opt.MaxAttempts);
                    await _db.SaveChangesAsync(ct);
                }
            }
            return (sent, failed);
        }

        private async Task<bool> SendOneAsync(EmailOutbox e, CancellationToken ct)
        {
            var f = await _db.FiscalInvoices.AsNoTracking().FirstOrDefaultAsync(x =>
                        x.SourceSystem == e.SourceSystem && x.SourceReference == e.SourceReference && x.DocType == e.DocType, ct)
                    ?? throw new InvalidOperationException("Fiscal invoice row not found.");
            if (f.Status != FiscalStatus.Signed)
                throw new InvalidOperationException("Invoice is not signed yet.");

            // A refund email goes to the customer of the invoice it refunds; a sale email is skipped if the invoice was cancelled later.
            var isRefund = f.DocType == FiscalDocType.NormalRefund;
            RefundEmailInfo? refund = null;
            int docEntry;
            if (isRefund)
            {
                refund = await ResolveRefundInfoAsync(f, ct);
                docEntry = refund.BaseDocEntry;
            }
            else
            {
                docEntry = int.Parse(f.SourceReference);
                var cxlRef = "CXL-" + f.SourceReference;
                var cancelledInSap = await _sap.Oinv.AsNoTracking()
                    .AnyAsync(i => i.DocEntry == docEntry && i.Canceled != "N", ct);
                var hasCancelRow = await _db.FiscalInvoices.AsNoTracking()
                    .AnyAsync(x => x.SourceSystem == f.SourceSystem
                                && x.SourceReference == cxlRef
                                && x.DocType == FiscalDocType.NormalRefund, ct);

                if (cancelledInSap || hasCancelRow)
                {
                    e.Status = EmailStatus.Skipped;
                    e.LastError = "Invoice was cancelled after signing; email not sent.";
                    await _db.SaveChangesAsync(ct);
                    return false;
                }
            }

            var (customerName, addresses) = await ResolveRecipientAsync(docEntry, ct);
            var testMode = !string.IsNullOrWhiteSpace(_opt.RedirectAllTo);
            // Live mode still refuses to send without a customer address; test mode goes to RedirectAllTo regardless.
            if (addresses.Count == 0 && !testMode)
                throw new InvalidOperationException("No valid customer email address on file in SAP.");

            var mail = _renderer.Render(f, customerName, refund);
            IReadOnlyList<string> to = addresses;

            if (testMode)
            {
                to = new[] { _opt.RedirectAllTo!.Trim() };
                var intended = addresses.Count == 0 ? "NO EMAIL ON FILE" : string.Join(", ", addresses);
                mail = mail with { Subject = $"[TEST for {intended}] {mail.Subject}" };
            }

            var requestId = await _sender.SendAsync(to, mail, ct);

            e.Attempts++;
            e.Status = EmailStatus.Sent;
            e.SentAt = DateTime.UtcNow;
            e.ToAddress = Trunc(string.Join("; ", to), 500);
            e.MessageId = requestId;
            e.LastError = null;
            await _db.SaveChangesAsync(ct);

            return true;
        }

        /// <summary>Works out which invoice a refund belongs to, its SDC number, and why it was refunded.</summary>
        private async Task<RefundEmailInfo> ResolveRefundInfoAsync(FiscalInvoice f, CancellationToken ct)
        {
            var sapEntry = f.SapDocEntry ?? throw new InvalidOperationException("Refund row has no SAP document entry.");

            int baseEntry;
            string reason;
            if (f.SapObjType == 14)   // A/R credit memo
            {
                var lines = await _sap.Rin1.AsNoTracking()
                    .Where(l => l.DocEntry == sapEntry)
                    .Select(l => new { l.BaseType, l.BaseEntry })
                    .ToListAsync(ct);
                baseEntry = InvoiceMapper.SingleInvoiceBase(lines.Select(l => (l.BaseType, l.BaseEntry)))
                    ?? throw new InvalidOperationException("Credit memo is not based on one single invoice.");
                reason = "a credit was raised for all or part of it";
            }
            else                      // invoice cancelled in SAP
            {
                baseEntry = sapEntry;
                reason = "the invoice was cancelled";
            }

            var baseRef = baseEntry.ToString();
            var original = await _db.FiscalInvoices.AsNoTracking().FirstOrDefaultAsync(x =>
                    x.SourceSystem == f.SourceSystem && x.SourceReference == baseRef
                    && x.DocType == FiscalDocType.NormalSale && x.Status == FiscalStatus.Signed, ct)
                ?? throw new InvalidOperationException($"Signed original invoice {baseRef} not found for this refund.");

            var docNum = Convert.ToString(await _sap.Oinv.AsNoTracking()
                .Where(i => i.DocEntry == baseEntry).Select(i => i.DocNum).FirstOrDefaultAsync(ct));
            if (string.IsNullOrEmpty(docNum) || docNum == "0") docNum = baseRef;

            return new RefundEmailInfo(baseEntry, docNum, original.SdcInvoiceNumber ?? "", reason);
        }

        private async Task<(string Name, List<string> Addresses)> ResolveRecipientAsync(int docEntry, CancellationToken ct)
        {
            var inv = await _sap.Oinv.AsNoTracking()
                .Where(i => i.DocEntry == docEntry)
                .Select(i => new { i.CardName, i.Email })
                .FirstOrDefaultAsync(ct);

            if (inv is null) return ("Customer", new List<string>());

            var list = new List<string>();
            var parts = (inv.Email ?? "").Split(new[] { ';', ',', ' ', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var p in parts)
                if (MailAddress.TryCreate(p, out var ma)) list.Add(ma.Address);

            return (string.IsNullOrWhiteSpace(inv.CardName) ? "Customer" : inv.CardName.Trim(),
                    list.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
    }
}