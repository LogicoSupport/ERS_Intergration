using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ERS_Intergration.Services
{
    /// <summary>
    /// One sweep = (1) queue new SAP invoices, (2) queue cancellations of already-signed invoices,
    /// (3) send everything that is due. The actual SDC call, locking and response handling stay in FiscalisationService.
    /// </summary>
    public class AutoPushService
    {
        private const string Sys = "EMA";
        private const int ArInvoice = 13;
        private static readonly int[] BackoffMinutes = { 1, 5, 15, 60, 240 };

        private readonly SapDbContext _sap;
        private readonly FiscalDbContext _db;
        private readonly FiscalisationService _fiscal;
        private readonly AutoPushOptions _opt;
        private readonly ILogger<AutoPushService> _log;

        public AutoPushService(SapDbContext sap, FiscalDbContext db, FiscalisationService fiscal,
                               IOptions<AutoPushOptions> opt, ILogger<AutoPushService> log)
        {
            _sap = sap; _db = db; _fiscal = fiscal; _opt = opt.Value; _log = log;
        }

        private DateTime StartFrom => _opt.StartFromDate!.Value.Date;
        private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
        private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

        private static DateTime NextAttempt(int attempts) =>
            DateTime.UtcNow.AddMinutes(BackoffMinutes[Math.Min(Math.Max(attempts, 1) - 1, BackoffMinutes.Length - 1)]);

        public async Task RunOnceAsync(CancellationToken ct)
        {
            var queued = await QueueNewInvoicesAsync(ct);
            var cancels = await QueueCancellationsAsync(ct);
            var (done, failed) = await ProcessDueAsync(ct);

            if (queued + cancels + done + failed > 0)
                _log.LogInformation(
                    "Auto-push: queued {Queued} invoice(s) and {Cancels} cancellation(s); {Done} done, {Failed} not completed",
                    queued, cancels, done, failed);
        }

        // 1. New invoices ---------------------------------------------------------------------------------

        private async Task<int> QueueNewInvoicesAsync(CancellationToken ct)
        {
            var from = Max(StartFrom, DateTime.Today.AddDays(-_opt.LookbackDays));

            // Canceled == "N" also excludes SAP's cancellation documents (CANCELED = 'C')
            var q = _sap.Oinv.AsNoTracking()
      .Where(x => x.CreateDate >= from && x.Canceled == "N")
      .OrderBy(x => x.DocEntry);
            var limited = _opt.TestLimit > 0 ? q.Take(_opt.TestLimit) : q;
            var candidates = await limited
                .Select(x => new { x.DocEntry, x.DocNum })
                .ToListAsync(ct);
            if (candidates.Count == 0) return 0;

            var refs = candidates.Select(c => c.DocEntry.ToString()).ToList();
            var known = (await _db.FiscalInvoices.AsNoTracking()
                .Where(f => f.SourceSystem == Sys && f.DocType == FiscalDocType.NormalSale && refs.Contains(f.SourceReference))
                .Select(f => f.SourceReference)
                .ToListAsync(ct)).ToHashSet();

            var now = DateTime.UtcNow;
            var added = 0;
            foreach (var c in candidates)
            {
                var sref = c.DocEntry.ToString();
                if (known.Contains(sref)) continue;

                _db.FiscalInvoices.Add(new FiscalInvoice
                {
                    SourceSystem = Sys,
                    SourceReference = sref,
                    SapObjType = ArInvoice,
                    SapDocEntry = c.DocEntry,
                    SapDocNum = Convert.ToInt32(c.DocNum),
                    DocType = FiscalDocType.NormalSale,
                    RequestId = $"INV-{c.DocEntry}",
                    RequestJson = "",
                    Status = FiscalStatus.Queued,
                    NextAttemptAt = now.AddMinutes(_opt.SettleMinutes),
                    UpdatedAt = now
                });
                added++;
            }
            if (added == 0) return 0;

            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex)
            {
                // e.g. the API endpoint inserted the same invoice at the same moment; next sweep sorts it out
                _log.LogWarning(ex, "Queueing new invoices hit a conflict; will retry next sweep");
                _db.ChangeTracker.Clear();
                return 0;
            }
            return added;
        }

        // 2. Cancelled after fiscalisation ---------------------------------------------------------------

        private async Task<int> QueueCancellationsAsync(CancellationToken ct)
        {
            var from = Max(StartFrom, DateTime.Today.AddDays(-_opt.CancellationLookbackDays));

            var cancelled = await _sap.Oinv.AsNoTracking()
                .Where(x => x.Canceled == "Y" && x.UpdateDate >= from)
                .Select(x => new { x.DocEntry, x.DocNum })
                .ToListAsync(ct);
            if (cancelled.Count == 0) return 0;

            var refs = cancelled.Select(c => c.DocEntry.ToString()).ToList();
            var rows = await _db.FiscalInvoices.AsNoTracking()
                .Where(f => f.SourceSystem == Sys && refs.Contains(f.SourceReference)
                         && (f.DocType == FiscalDocType.NormalSale || f.DocType == FiscalDocType.Cancellation))
                .Select(f => new { f.SourceReference, f.DocType, f.Status })
                .ToListAsync(ct);

            var signed = rows.Where(r => r.DocType == FiscalDocType.NormalSale && r.Status == FiscalStatus.Signed)
                             .Select(r => r.SourceReference).ToHashSet();
            var haveCancel = rows.Where(r => r.DocType == FiscalDocType.Cancellation)
                                 .Select(r => r.SourceReference).ToHashSet();

            var now = DateTime.UtcNow;
            var added = 0;
            foreach (var c in cancelled)
            {
                var sref = c.DocEntry.ToString();
                if (!signed.Contains(sref) || haveCancel.Contains(sref)) continue;

                _db.FiscalInvoices.Add(new FiscalInvoice
                {
                    SourceSystem = Sys,
                    SourceReference = sref,
                    SapObjType = ArInvoice,
                    SapDocEntry = c.DocEntry,
                    SapDocNum = Convert.ToInt32(c.DocNum),
                    DocType = FiscalDocType.Cancellation,
                    RequestId = $"CXL-{c.DocEntry}",
                    RequestJson = "",
                    Status = FiscalStatus.Queued,
                    NextAttemptAt = now,
                    UpdatedAt = now
                });
                _log.LogWarning("Invoice {DocNum} was cancelled in SAP after it was fiscalised; cancellation queued for ERS", c.DocNum);
                added++;
            }
            if (added == 0) return 0;

            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex)
            {
                _log.LogWarning(ex, "Queueing cancellations hit a conflict; will retry next sweep");
                _db.ChangeTracker.Clear();
                return 0;
            }
            return added;
        }

        // 3. Send what is due -----------------------------------------------------------------------------

        private async Task<(int Done, int Failed)> ProcessDueAsync(CancellationToken ct)
        {
            var now = DateTime.UtcNow;
            // Only rows this worker owns (NextAttemptAt set). Pending rows belong to PendingRecoveryWorker.
            var due = await _db.FiscalInvoices
                .Where(f => f.SourceSystem == Sys && f.NextAttemptAt != null && f.NextAttemptAt <= now
                         && (f.Status == FiscalStatus.Queued || f.Status == FiscalStatus.Failed))
                .OrderBy(f => f.NextAttemptAt)
                .Take(_opt.BatchSize)
                .ToListAsync(ct);

            int done = 0, failed = 0, consecutive = 0;
            foreach (var row in due)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var status = await ProcessOneAsync(row, ct);
                    switch (status)
                    {
                        case FiscalStatus.Signed: done++; consecutive = 0; break;
                        case FiscalStatus.Skipped: done++; break;
                        default: failed++; consecutive++; break;   // Pending / Failed / NeedsReview from the SDC call
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (DbUpdateConcurrencyException)
                {
                    // another worker (recovery) touched the row; leave it to them
                    _db.ChangeTracker.Clear();
                }
                catch (Exception ex)
                {
                    failed++;
                    if (ex is not InvalidOperationException) consecutive++;   // bad SAP data says nothing about the SDC
                    await RecordFailureAsync(row, ex);
                }

                if (consecutive >= _opt.MaxConsecutiveFailures)
                {
                    _log.LogWarning("Auto-push paused for this sweep after {Count} consecutive SDC-side failures", consecutive);
                    break;
                }
            }
            return (done, failed);
        }

        private async Task<FiscalStatus> ProcessOneAsync(FiscalInvoice row, CancellationToken ct)
        {
            var docEntry = Convert.ToInt32(row.SapDocEntry);
            var docNum = Convert.ToInt32(row.SapDocNum);

            FiscalInvoice result;
            if (row.DocType == FiscalDocType.Cancellation)
            {
                result = await _fiscal.SubmitCancellationAsync(row);
            }
            else
            {
                // Cancelled in SAP before we ever sent it: nothing to fiscalise
                var state = await _sap.Oinv.AsNoTracking()
                    .Where(x => x.DocEntry == docEntry)
                    .Select(x => x.Canceled)
                    .FirstOrDefaultAsync(ct);
                if (state == "Y" || state == "C")
                {
                    row.Status = FiscalStatus.Skipped;
                    row.ErrorCode = "CANCELLED_BEFORE_SEND";
                    row.ErrorMessage = "Cancelled in SAP before it was fiscalised.";
                    row.NextAttemptAt = null;
                    row.UpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return FiscalStatus.Skipped;
                }

                result = await _fiscal.SubmitSaleAsync(docNum);
            }

            switch (result.Status)
            {
                case FiscalStatus.Signed:
                    result.NextAttemptAt = null;
                    result.ErrorCode = null;
                    break;
                case FiscalStatus.Pending:
                    result.NextAttemptAt = null;      // PendingRecoveryWorker verifies it with the SDC
                    break;
                default:                               // Failed: the SDC definitively refused it
                    result.ErrorCode = "SDC_REJECTED";
                    if (result.Attempts >= _opt.MaxAttempts)
                    {
                        result.Status = FiscalStatus.NeedsReview;
                        result.NextAttemptAt = null;
                    }
                    else result.NextAttemptAt = NextAttempt(result.Attempts);
                    break;
            }
            result.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return result.Status;
        }

        /// <summary>Mapping/SAP errors are thrown before the row is touched, so the bookkeeping happens here.</summary>
        private async Task RecordFailureAsync(FiscalInvoice row, Exception ex)
        {
            _db.ChangeTracker.Clear();

            var attempts = row.Attempts + 1;
            var giveUp = attempts >= _opt.MaxAttempts;
            var status = giveUp ? FiscalStatus.NeedsReview : FiscalStatus.Failed;
            DateTime? next = giveUp ? null : NextAttempt(attempts);
            var code = ex is InvalidOperationException ? "MAPPING" : "UNEXPECTED";
            var message = Trunc(ex.Message, 1000);
            var sref = row.SourceReference;
            var docType = row.DocType;

            _log.LogWarning(ex, "Auto-push failed for {Type} {Ref} (attempt {Attempt}/{Max})",
                docType, sref, attempts, _opt.MaxAttempts);

            // Bulk update on purpose: bypasses stale tracked state, and the Where keeps us from
            // overwriting a row the recovery worker has just moved to Signed.
            await _db.FiscalInvoices
                .Where(f => f.SourceSystem == Sys && f.SourceReference == sref && f.DocType == docType
                         && (f.Status == FiscalStatus.Queued || f.Status == FiscalStatus.Failed))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(f => f.Attempts, attempts)
                    .SetProperty(f => f.Status, status)
                    .SetProperty(f => f.NextAttemptAt, next)
                    .SetProperty(f => f.ErrorCode, code)
                    .SetProperty(f => f.ErrorMessage, message)
                    .SetProperty(f => f.UpdatedAt, DateTime.UtcNow));
        }
    }
}
