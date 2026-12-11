using ERS_Intergration.Models;
using Microsoft.Extensions.Options;
using QRCoder;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ERS_Intergration.Services
{
    public record RenderedEmail(string Subject, string Html, string Text, byte[]? QrPng);

    /// <summary>What a refund email needs to know about the invoice it refunds.</summary>
    public record RefundEmailInfo(int BaseDocEntry, string OriginalInvoiceNumber, string OriginalSdcInvoiceNumber, string Reason);

    /// <summary>
    /// Builds the customer email from what the SDC returned (stored on the FiscalInvoice row) plus the request we sent
    /// (line items). Nothing is read from SAP here, so the email always matches what was actually fiscalised.
    /// </summary>
    public class InvoiceEmailRenderer
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly EmailOptions _o;

        public InvoiceEmailRenderer(IOptions<EmailOptions> opt) => _o = opt.Value;

        public RenderedEmail Render(FiscalInvoice f, string customerName, RefundEmailInfo? refund = null)
        {
            var isRefund = f.DocType == FiscalDocType.NormalRefund;
            if (isRefund && refund is null)
                throw new InvalidOperationException("A refund email needs the original invoice details.");
            var noun = isRefund ? "refund" : "invoice";
            var accent = isRefund ? RefundAccent : Accent();

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(f.RequestJson) ? "{}" : f.RequestJson);
            var root = doc.RootElement;

            var invoiceNo = Str(root, "invoiceNumber") ?? f.SourceReference;
            var total = Convert.ToDecimal(f.TotalAmount);
            var vat = Convert.ToDecimal(f.TotalTax);
            var subTotal = total - vat;
            var issued = Local(Dto(f.SdcDateTime));
            var issuedText = issued.ToString("dd MMM yyyy, HH:mm", Inv);
            var verifyUrl = SafeUrl(f.VerificationUrl);

            var rows = new StringBuilder();
            if (Prop(root, "items") is JsonElement { ValueKind: JsonValueKind.Array } items)
            {
                var i = 0;
                foreach (var it in items.EnumerateArray())
                {
                    var bg = i++ % 2 == 0 ? "#ffffff" : "#f8fafc";
                    rows.Append($"<tr style=\"background:{bg};\">")
                        .Append($"<td style=\"{Cell}\">{Enc(Str(it, "name") ?? "Item")}</td>")
                        .Append($"<td align=\"center\" style=\"{Cell}\">{Dec(it, "quantity").ToString("0.##", Inv)}</td>")
                        .Append($"<td align=\"right\" style=\"{Cell}\">{Money(Dec(it, "unitPrice"))}</td>")
                        .Append($"<td align=\"right\" style=\"{Cell}font-weight:600;\">{Money(Dec(it, "totalAmount"))}</td>")
                        .Append("</tr>");
                }
            }

            var logo = string.IsNullOrWhiteSpace(_o.LogoUrl)
                ? Enc(_o.CompanyName)
                : $"<img src=\"{Enc(_o.LogoUrl)}\" alt=\"{Enc(_o.CompanyName)}\" height=\"36\" style=\"height:36px;\">";

            var support = string.IsNullOrWhiteSpace(_o.SupportEmail)
                ? ""
                : $"Questions about this {noun}? Contact <a href=\"mailto:{Enc(_o.SupportEmail)}\" style=\"color:{accent};\">{Enc(_o.SupportEmail)}</a>.";

            var map = new Dictionary<string, string>
            {
                ["CompanyName"] = Enc(_o.CompanyName),
                ["LogoBlock"] = logo,                                   // already safe HTML
                ["Accent"] = accent,
                ["Preheader"] = Enc($"{(isRefund ? "Refund" : "Invoice")} {invoiceNo} - total {Money(total)} - verified by ERS"),
                ["InvoiceNumber"] = Enc(invoiceNo),
                ["IssueDate"] = Enc(issuedText),
                ["CustomerName"] = Enc(customerName),
                ["ItemRows"] = rows.ToString(),                         // already safe HTML
                ["SubTotal"] = Money(subTotal),
                ["Vat"] = Money(vat),
                ["Total"] = Money(total),
                ["VerifyUrl"] = Enc(verifyUrl),
                ["SdcInvoiceNumber"] = Enc(f.SdcInvoiceNumber ?? ""),
                ["Counter"] = Enc(f.InvoiceCounter ?? ""),
                ["SdcTime"] = Enc(issuedText),
                ["Journal"] = Enc(f.Journal ?? ""),
                ["SupportLine"] = support,                              // already safe HTML
                ["OriginalInvoiceNumber"] = Enc(refund?.OriginalInvoiceNumber),
                ["OriginalSdcInvoiceNumber"] = Enc(refund?.OriginalSdcInvoiceNumber),
                ["RefundReason"] = Enc(refund?.Reason)
            };

            var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", isRefund ? "InvoiceRefundEmail.html" : "InvoiceEmail.html"));
            foreach (var kv in map) html = html.Replace("{{" + kv.Key + "}}", kv.Value);

            var text = new StringBuilder()
                .AppendLine(isRefund ? $"Refund receipt {invoiceNo} - {_o.CompanyName}" : $"Tax invoice {invoiceNo} - {_o.CompanyName}")
                .AppendLine()
                .AppendLine($"Dear {customerName},")
                .AppendLine(isRefund
                    ? $"A refund has been issued against invoice {refund!.OriginalInvoiceNumber} (SDC {refund.OriginalSdcInvoiceNumber}) because {refund.Reason}. The refund has been fiscalised with the Eswatini Revenue Service."
                    : "Thank you for your business. Your invoice has been fiscalised with the Eswatini Revenue Service.")
                .AppendLine()
                .AppendLine($"Issued: {issuedText}")
                .AppendLine($"{(isRefund ? "Total refunded" : "Total")}: {Money(total)} (VAT {Money(vat)})")
                .AppendLine()
                .AppendLine($"Verify this {noun}: {verifyUrl}")
                .AppendLine($"SDC {noun} number: {f.SdcInvoiceNumber}")
                .AppendLine($"Invoice counter: {f.InvoiceCounter}")
                .ToString();

            var subject = isRefund ? $"Refund receipt {invoiceNo} from {_o.CompanyName}" : $"Tax invoice {invoiceNo} from {_o.CompanyName}";
            return new RenderedEmail(subject, html, text, QrPng(f));
        }

        // --- helpers ------------------------------------------------------------------------------------

        private const string RefundAccent = "#b45309";   // amber, so a refund is not mistaken for an invoice

        private const string Cell = "padding:10px 12px;font-family:'Segoe UI',Arial,sans-serif;font-size:13px;color:#243b53;border-bottom:1px solid #e4e9f0;";

        private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");
        private static DateTimeOffset Dto(DateTimeOffset? v) => v ?? default;
        private string Money(decimal v) => $"{_o.CurrencySymbol} {v.ToString("N2", Inv)}";
        private string Accent() => Regex.IsMatch(_o.AccentColor ?? "", "^#[0-9a-fA-F]{3,8}$") ? _o.AccentColor! : "#12805c";

        private static string SafeUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
                ? u.ToString() : "#";

        private DateTime Local(DateTimeOffset utc)
        {
            foreach (var id in new[] { _o.TimeZoneId, "Africa/Mbabane", "South Africa Standard Time" })
            {
                try { return TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.FindSystemTimeZoneById(id)).DateTime; }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
            }
            return utc.ToOffset(TimeSpan.FromHours(2)).DateTime;   // Eswatini is UTC+2 all year
        }

        // The SDC may return the QR as a base64 PNG or only give us the verification URL. Handle both.
        private static byte[]? QrPng(FiscalInvoice f)
        {
            var raw = f.VerificationQrCode?.Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                var b64 = raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? raw[(raw.IndexOf(',') + 1)..] : raw;
                try
                {
                    var bytes = Convert.FromBase64String(b64);
                    if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                        return bytes;
                }
                catch (FormatException) { /* not base64: fall through and draw it ourselves */ }
            }

            var payload = !string.IsNullOrWhiteSpace(f.VerificationUrl) ? f.VerificationUrl : raw;
            if (string.IsNullOrWhiteSpace(payload)) return null;

            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            return new PngByteQRCode(data).GetGraphic(8);
        }

        // RequestJson was stored with default serialisation; look properties up case-insensitively so either casing works.
        private static JsonElement? Prop(JsonElement el, string name)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in el.EnumerateObject())
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
            return null;
        }

        private static string? Str(JsonElement el, string name) =>
            Prop(el, name) is JsonElement { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

        private static decimal Dec(JsonElement el, string name) =>
            Prop(el, name) is JsonElement { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : 0m;
    }
}