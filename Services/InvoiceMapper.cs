using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using ERS_Intergration.Models.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace ERS_Intergration.Services
{
    public class InvoiceMapper
    {
        private readonly Dictionary<string, string> _labels;
        private static decimal R(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
        private readonly SapDbContext _db;
        private readonly EmaDbContext _ema;

        public InvoiceMapper(IConfiguration cfg, SapDbContext dbContext, EmaDbContext emaContext)
        {

            _labels = cfg.GetSection("TaxLabels").Get<Dictionary<string, string>>() ?? new();
            _db = dbContext;
            _ema = emaContext;
        }
        // for now we will make it to accept an invoice number but for production this needs to be automatic

        public async Task<InvoiceRequest> MapSales(int docNum)
        {
            //for now cashier will be a string we pass but we will have to look at who invoked that invoice
            if (docNum <= 0)
            {
                throw new InvalidOperationException("Invoice number required");
            }
            var invoice = await _db.Oinv.FirstOrDefaultAsync(x => x.DocNum == docNum);

            if (invoice == null)
            {
                throw new InvalidOperationException(
                    $"Invoice with Docnum '{docNum}' was not found in SAP."
                );
            }


            var lines = await _db.Inv1
                .Where(l => l.DocEntry == invoice.DocEntry)
                .ToListAsync();

            if (invoice.Canceled == "Y")
            {
                throw new InvalidOperationException(
                    "Canceled invoices cannot be processed. Invoice is cancelled in SAP."
                );
            }

            if (lines.Count == 0)
            {
                throw new InvalidOperationException("Invoice has no lines");
            }
            var taxId = invoice.LicTradNum?.Trim();
            var b2b = !string.IsNullOrEmpty(taxId);

            var req = new InvoiceRequest
            {
                // Using "now": which date goes on a fiscal invoice for an older SAP invoice is a question for ERS
                DateAndTimeOfIssue = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                InvoiceNumber = invoice.DocNum.ToString(),
                Cashier = await ResolveCashierAsync(invoice)
            };
            foreach (var l in lines)
            {
                var qty = Convert.ToDecimal(l.Quantity);
                var price = Convert.ToDecimal(l.Price);        // after line discount (PriceBefDi is before)
                var net = Convert.ToDecimal(l.LineTotal);      // excl. VAT
                var gross = Convert.ToDecimal(l.GTotal);       // incl. VAT
                if (qty <= 0) throw new InvalidOperationException($"Line {l.LineNum}: quantity must be positive.");
                if (Math.Abs(price * qty - net) > 0.02m)
                    throw new InvalidOperationException($"Line {l.LineNum}: price x quantity does not match line total.");

                var vg = l.VatGroup?.Trim() ?? "";
                if (!_labels.TryGetValue(vg, out var label))
                    throw new InvalidOperationException($"No SDC tax label configured for SAP tax code '{vg}' (line {l.LineNum}).");

                req.Items.Add(new ItemDto
                {
                    Name = l.Dscription ?? l.ItemCode ?? "Item",
                    Quantity = qty,
                    Labels = { label },
                    UnitPriceTaxExcluded = price,
                    TaxableAmount = R(net),
                    UnitPrice = R(gross / qty),
                    TotalAmount = R(gross),
                    ItemAdditionalFields = { ["unit"] = l.UnitMsr ?? "unit", ["itemCode"] = l.ItemCode ?? "" }
                });
            }

            var total = req.Items.Sum(i => i.TotalAmount);
            if (Math.Abs(total - Convert.ToDecimal(invoice.DocTotal)) > 0.05m)
                throw new InvalidOperationException($"Line totals ({total}) differ from SAP document total ({invoice.DocTotal}): header discount or rounding?");

            // Placeholder until ERS confirms the payment type for credit sales
            req.Payment.Add(new PaymentDto { Amount = total, PaymentType = "Other" });

            if (b2b)
            {
                req.InvoiceCategory = "B2B";
                req.BuyerId = taxId;
                req.InvoiceAdditionalFields = new()
                {
                    ["buyerName"] = invoice.CardName ?? "",
                    ["buyerAddress"] = (invoice.Address ?? "").Replace("\r\n", ", ").Replace("\n", ", ")
                };
            }
            return req;
        }

        private static readonly HashSet<string> PaymentTypes = new(StringComparer.OrdinalIgnoreCase)
    { "Cash", "Card", "Check", "WireTransfer", "Voucher", "MobileMoney", "Other" };
        //please not that The SDC needs the VAT-inclusive total per line, and the mapper doesn’t know the rates (the SDC does).
        //So the caller must send LineTotalInclVat. Both Macmobile and EMA already have it.
        public InvoiceRequest MapSales(FiscaliseSaleRequest s)
        {
            if (s.Lines.Count == 0) throw new InvalidOperationException("Invoice has no lines");
            if (s.Payments.Count == 0) throw new InvalidOperationException("At least one payment is required");
            if (string.IsNullOrWhiteSpace(s.Cashier)) throw new InvalidOperationException("Cashier is required");


            var req = new InvoiceRequest
            {
                DateAndTimeOfIssue = s.InvoiceDate.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                InvoiceNumber = s.SourceReference,
                Cashier = s.Cashier
            };

            var n = 0;
            foreach (var l in s.Lines)
            {
                n++;
                if (l.Quantity <= 0) throw new InvalidOperationException($"Line {n}: quantity must be positive.");
                if (Math.Abs(l.UnitPrice * l.Quantity - l.LineTotal) > 0.02m)
                    throw new InvalidOperationException($"Line {n}: price x quantity does not match line total.");
                if (l.LineTotalInclVat < l.LineTotal)
                    throw new InvalidOperationException($"Line {n}: total incl. VAT is less than total excl. VAT.");

                var vg = l.VatGroup?.Trim() ?? "";
                if (!_labels.TryGetValue(vg, out var label))
                    throw new InvalidOperationException($"No SDC tax label configured for VAT group '{vg}' (line {n}).");

                req.Items.Add(new ItemDto
                {
                    Name = l.Description ?? l.ItemCode ?? "Item",
                    Quantity = l.Quantity,
                    Labels = { label },
                    UnitPriceTaxExcluded = l.UnitPrice,
                    TaxableAmount = R(l.LineTotal),
                    UnitPrice = R(l.LineTotalInclVat / l.Quantity),
                    TotalAmount = R(l.LineTotalInclVat),
                    ItemAdditionalFields = { ["unit"] = l.Unit ?? "unit", ["itemCode"] = l.ItemCode ?? "" }
                });
            }

            var total = req.Items.Sum(i => i.TotalAmount);
            if (s.InvoiceTotal.HasValue && Math.Abs(total - s.InvoiceTotal.Value) > 0.05m)
                throw new InvalidOperationException($"Line totals ({total}) differ from invoice total ({s.InvoiceTotal}).");

            foreach (var p in s.Payments)
            {
                if (!PaymentTypes.Contains(p.PaymentType))
                    throw new InvalidOperationException($"Unknown payment type '{p.PaymentType}'.");
                req.Payment.Add(new PaymentDto { Amount = R(p.Amount), PaymentType = p.PaymentType });
            }

            var paid = req.Payment.Sum(p => p.Amount);
            if (Math.Abs(paid - total) > 0.05m)
                throw new InvalidOperationException($"Payments ({paid}) do not match invoice total ({total}).");

            return req;
        }
        // ---- Refunds: invoiceType = Normal, transactionType = Refund, referencing the signed invoice -----------
        // Triggered by (a) a posted SAP A/R Credit Memo (ORIN/RIN1) copied from an invoice, partial or full, and
        // (b) an invoice cancelled in SAP (OINV.Canceled = 'Y'), which is refunded in full.
        // ReferentDocumentNumber is NOT set here: FiscalisationService fills it from the signed NormalSale row.

        private const int ArInvoiceObjType = 13;

        private sealed record RefundLine(int LineNum, string? Description, string? ItemCode, string? Unit,
                                         decimal Quantity, decimal Price, decimal Net, decimal Gross, string? VatGroup);

        /// <summary>The single A/R invoice all lines of a credit memo were copied from; null if lines have no base, or different bases.</summary>
        public static int? SingleInvoiceBase(IEnumerable<(int? BaseType, int? BaseEntry)> lines)
        {
            var bases = lines
                .Select(l => l.BaseType == ArInvoiceObjType ? l.BaseEntry : null)
                .Distinct()
                .ToList();
            return bases.Count == 1 ? bases[0] : null;
        }

        public async Task<(InvoiceRequest Request, int BaseInvoiceDocEntry)> MapCreditMemo(int docEntry)
        {
            var memo = await _db.Orin.AsNoTracking().FirstOrDefaultAsync(x => x.DocEntry == docEntry)
                ?? throw new InvalidOperationException($"Credit memo DocEntry '{docEntry}' was not found in SAP.");

            if (memo.Canceled != "N")
                throw new InvalidOperationException($"Credit memo {memo.DocNum} is cancelled in SAP and cannot be sent.");

            var lines = await _db.Rin1.AsNoTracking()
                .Where(l => l.DocEntry == docEntry)
                .OrderBy(l => l.LineNum)
                .ToListAsync();
            if (lines.Count == 0)
                throw new InvalidOperationException($"Credit memo {memo.DocNum} has no lines.");

            var baseEntry = SingleInvoiceBase(lines.Select(l => (l.BaseType, l.BaseEntry)))
                ?? throw new InvalidOperationException(
                    $"Credit memo {memo.DocNum} is not based on one single A/R invoice, so there is no signed invoice to refer to. Needs a manual decision.");

            var items = lines.Select(l => new RefundLine(
                l.LineNum, l.Dscription, l.ItemCode, l.UnitMsr,
                Convert.ToDecimal(l.Quantity), Convert.ToDecimal(l.Price),
                Convert.ToDecimal(l.LineTotal), Convert.ToDecimal(l.GTotal), l.VatGroup)).ToList();

            var req = BuildRefundRequest(
                $"CM-{memo.DocNum}", await ResolveSapUserCashierAsync(memo.UserSign),
                Convert.ToDecimal(memo.DocTotal), memo.LicTradNum, memo.CardName, memo.Address, items);

            return (req, baseEntry);
        }

        public async Task<InvoiceRequest> MapCancelledInvoice(int docEntry)
        {
            var inv = await _db.Oinv.AsNoTracking().FirstOrDefaultAsync(x => x.DocEntry == docEntry)
                ?? throw new InvalidOperationException($"Invoice DocEntry '{docEntry}' was not found in SAP.");

            if (inv.Canceled != "Y")
                throw new InvalidOperationException($"Invoice {inv.DocNum} is not cancelled in SAP.");

            // If part of it was already credited, refunding the whole invoice again would refund twice.
            var hasLiveCreditMemo = await _db.Rin1.AsNoTracking()
                .Join(_db.Orin.AsNoTracking().Where(o => o.Canceled == "N"), l => l.DocEntry, o => o.DocEntry, (l, o) => l)
                .AnyAsync(l => l.BaseType == ArInvoiceObjType && l.BaseEntry == docEntry);
            if (hasLiveCreditMemo)
                throw new InvalidOperationException(
                    $"Invoice {inv.DocNum} is cancelled but also has a credit memo against it. Refunding both would refund twice. Needs a manual decision.");

            var lines = await _db.Inv1.AsNoTracking()
                .Where(l => l.DocEntry == docEntry)
                .OrderBy(l => l.LineNum)
                .ToListAsync();
            if (lines.Count == 0)
                throw new InvalidOperationException($"Invoice {inv.DocNum} has no lines.");

            var items = lines.Select(l => new RefundLine(
                l.LineNum, l.Dscription, l.ItemCode, l.UnitMsr,
                Convert.ToDecimal(l.Quantity), Convert.ToDecimal(l.Price),
                Convert.ToDecimal(l.LineTotal), Convert.ToDecimal(l.GTotal), l.VatGroup)).ToList();

            return BuildRefundRequest(
                $"CXL-{inv.DocNum}", await ResolveSapUserCashierAsync(inv.UserSign),
                Convert.ToDecimal(inv.DocTotal), inv.LicTradNum, inv.CardName, inv.Address, items);
        }

        private InvoiceRequest BuildRefundRequest(string invoiceNumber, string cashier, decimal docTotal,
            string? rawTaxId, string? cardName, string? address, List<RefundLine> lines)
        {
            var taxId = rawTaxId?.Trim();

            var req = new InvoiceRequest
            {
                DateAndTimeOfIssue = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                InvoiceType = "Normal",
                TransactionType = "Refund",
                InvoiceNumber = invoiceNumber,
                Cashier = cashier
            };

            foreach (var l in lines)
            {
                // Amounts stay positive: the sandbox accepted a positive Normal + Refund (NR) receipt.
                if (l.Quantity <= 0) throw new InvalidOperationException($"Line {l.LineNum}: quantity must be positive.");
                if (Math.Abs(l.Price * l.Quantity - l.Net) > 0.02m)
                    throw new InvalidOperationException($"Line {l.LineNum}: price x quantity does not match line total.");

                var vg = l.VatGroup?.Trim() ?? "";
                if (!_labels.TryGetValue(vg, out var label))
                    throw new InvalidOperationException($"No SDC tax label configured for SAP tax code '{vg}' (line {l.LineNum}).");

                req.Items.Add(new ItemDto
                {
                    Name = l.Description ?? l.ItemCode ?? "Item",
                    Quantity = l.Quantity,
                    Labels = { label },
                    UnitPriceTaxExcluded = l.Price,
                    TaxableAmount = R(l.Net),
                    UnitPrice = R(l.Gross / l.Quantity),
                    TotalAmount = R(l.Gross),
                    ItemAdditionalFields = { ["unit"] = l.Unit ?? "unit", ["itemCode"] = l.ItemCode ?? "" }
                });
            }

            var total = req.Items.Sum(i => i.TotalAmount);
            if (Math.Abs(total - docTotal) > 0.05m)
                throw new InvalidOperationException($"Line totals ({total}) differ from SAP document total ({docTotal}): header discount or rounding?");

            // Same placeholder as sales until ERS confirms the refund payment type
            req.Payment.Add(new PaymentDto { Amount = total, PaymentType = "Other" });

            if (!string.IsNullOrEmpty(taxId))
            {
                req.InvoiceCategory = "B2B";
                req.BuyerId = taxId;
                req.InvoiceAdditionalFields = new()
                {
                    ["buyerName"] = cardName ?? "",
                    ["buyerAddress"] = (address ?? "").Replace("\r\n", ", ").Replace("\n", ", ")
                };
            }
            return req;
        }

        /// <summary>Cashier for refunds: the SAP user who posted the document (the EMA audit table is keyed by invoice, not credit memo).</summary>
        private async Task<string> ResolveSapUserCashierAsync(short? userSign)
        {
            var sapUser = await _db.Ousrs.AsNoTracking()
                .Where(u => u.Userid == userSign)
                .Select(u => new { u.UserCode, u.UName })
                .FirstOrDefaultAsync();

            if (sapUser != null && !string.Equals(sapUser.UserCode?.Trim(), "EMA", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(sapUser.UName)) return sapUser.UName.Trim();
                if (!string.IsNullOrWhiteSpace(sapUser.UserCode)) return sapUser.UserCode.Trim();
            }

            return _labels.TryGetValue("DefaultCashier", out var fallback) && !string.IsNullOrWhiteSpace(fallback)
                ? fallback
                : "MacMobile";
        }

        private async Task<string> ResolveCashierAsync(Oinv invoice)
        {
            var docEntryStr = invoice.DocEntry.ToString();
            var docNumStr = invoice.DocNum.ToString();

            var auditCodes = await _ema.Zaud.AsNoTracking()
                .Where(z => z.DocEntry != null && z.UserCode != null &&
                           (z.DocEntry.Trim() == docEntryStr || z.DocEntry.Trim() == docNumStr))
                .Select(z => z.UserCode!.Trim())
                .ToListAsync();

            if (auditCodes.Count > 0)
            {
                var empName = await _ema.Zemp.AsNoTracking()
                    .Where(e => e.PersonnelCode != null && auditCodes.Contains(e.PersonnelCode.Trim()))
                    .Select(e => e.Name)
                    .FirstOrDefaultAsync(n => !string.IsNullOrWhiteSpace(n));

                if (!string.IsNullOrWhiteSpace(empName))
                    return empName.Trim();
            }

            var sapUser = await _db.Ousrs.AsNoTracking()
                .Where(u => u.Userid == invoice.UserSign)
                .Select(u => new { u.UserCode, u.UName })
                .FirstOrDefaultAsync();

            if (sapUser != null && !string.Equals(sapUser.UserCode?.Trim(), "EMA", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(sapUser.UName))
                    return sapUser.UName.Trim();
                if (!string.IsNullOrWhiteSpace(sapUser.UserCode))
                    return sapUser.UserCode.Trim();
            }

            return _labels.TryGetValue("DefaultCashier", out var fallback) && !string.IsNullOrWhiteSpace(fallback)
                ? fallback
                : "MacMobile";
        }

    }
}