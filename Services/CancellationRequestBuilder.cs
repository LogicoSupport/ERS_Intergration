using ERS_Intergration.Models;
using ERS_Intergration.Models.Dtos;

namespace ERS_Intergration.Services
{
    /// <summary>
    /// Builds the payload that tells ERS an already-fiscalised invoice was cancelled.
    ///
    /// DELIBERATELY FAIL-CLOSED: until the exact ERS cancellation fields are filled in below, this throws.
    /// The row then ends up as NeedsReview in the dashboard. Do NOT return an unchanged copy of the original
    /// request here: that would be sent to ERS as a second normal sale.
    /// </summary>
    public static class CancellationRequestBuilder
    {
        public static InvoiceRequest Build(FiscalInvoice original, DateTime now)
        {
            // Sketch of what goes here once the ERS spec is confirmed (field names/values are NOT confirmed):
            //
            //   var req = JsonSerializer.Deserialize<InvoiceRequest>(original.RequestJson)!;
            //   req.DateAndTimeOfIssue = now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
            //   req.<InvoiceType field> = "<ERS cancelled value>";
            //   req.<referent document field> = original.SdcInvoiceNumber;   // if ERS wants a reference to the original
            //   // amounts: same as original or negated? (ERS spec)
            //   return req;

            throw new InvalidOperationException(
                "Cancellation payload is not configured yet. Fill in CancellationRequestBuilder.Build with the ERS cancellation fields.");
        }
    }
}
