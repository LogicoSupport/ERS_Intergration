# ERS Fiscalisation API: known bugs and open items

Companion to `README.md`. Kept separate so each item is easy to find when we come back to it.
Reviewed against the code delivered up to 2026-12-11 (refund rework and refund emails; plus sandbox `v4/invoices` docType testing).

**Severity:** *Blocker* = must be closed (or accepted in writing) before production. *High* = fix before or shortly after go-live. *Medium* / *Low* = schedule.

## Summary

| ID | Severity | Area | Short description | Status |
|---|---|---|---|---|
| KB-01 | **Blocker** | Refunds | Cancellation stub rebuilt as Normal + Refund (credit memos and cancellations); off by default; ERS/sandbox confirmation outstanding | Fixed in code, verify |
| KB-02 | **Blocker** | SDC recovery | SDC lookup route for Pending invoices is unconfirmed | Open (verify) |
| KB-03 | High | SDC recovery | Recovered "SDC never received it" rows are never retried by auto-push | Open |
| KB-04 | High | SDC recovery | Unreadable recovery answer leaves the row Pending silently | Open |
| KB-05 | High | Design | Two ways in for EMA invoices; RequestId formats differ | Open (decision) |
| KB-06 | High | Email | Email can already be sent before a later cancellation | Open |
| KB-07 | Medium | Auto-push | Worker does not guard a missing `StartFromDate` | Open |
| KB-08 | Medium | Auto-push | `AutoPush:Enabled` defaults to true when the key is missing | Open |
| KB-09 | Medium | Auto-push | Invoices older than `LookbackDays` are silently never picked up | Open |
| KB-10 | Medium | Auto-push | Duplicate `DocNum` leaves an invoice in `NeedsReview` forever | Open |
| KB-11 | Low | Auto-push | Interval defaults differ and have no minimum | Open |
| KB-12 | Low | Time zones | Server-local dates, hard-coded `+2`, Windows time-zone id | Open (verify) |
| KB-13 | Low | Email | Resend overwrites the outbox row; history only in the audit log | Open |
| KB-14 | Low | Email | At-least-once delivery can duplicate an email | By design |
| KB-15 | Medium | Admin | LDAP package/version compatibility | Verify |
| KB-16 | Medium | Hardening | Login throttle, token lifetime, roles, Graph scope, API rate limiting | Open |
| KB-17 | Low | Scope | Features not built yet | Open |
| KB-18 | Medium | Refunds | Total refunds against one invoice are not capped at the invoice total | Open |
| KB-19 | Medium | Admin | Refund rows cannot be retried or skipped from the admin UI | Open (verify) |
| KB-20 | Medium | Refunds | A credit memo whose invoice is not signed waits silently, and is lost after the lookback window | Open |
| KB-21 | Medium | Refunds | A credit memo or cancellation reversed after its refund was signed is not handled | Open |
| KB-22 | Low | Refunds | Credit memos with mixed/multiple base invoices need a manual decision; refund cashier is the SAP posting user | By design |

---

## Blockers

### KB-01: Refund sending was an incomplete stub: rebuilt, ERS confirmation outstanding
- **Original problem:** `BuildCancellationRequestAsync` built an incomplete `InvoiceRequest` (`Cashier = "Test Cashier"`, no `InvoiceType`, `TransactionType`, `ReferentDocumentNumber`, items, payments or tax labels), and cancellations were triggered only by `OINV.Canceled = 'Y'`, which misses partial credits (a credit memo leaves the invoice un-cancelled).
- **Sandbox finding on `v4/invoices` (unchanged):** `invoiceType` `"Cancellation"`, `"DebitNote"` and `"CreditNote"` return `400` / `2805`. `invoiceType = "Normal"`, `transactionType = "Refund"`, `referentDocumentNumber = "<original SdcInvoiceNumber>"` returns `200` and an `NR` receipt.
- **What was done (code):**
  - Refunds are `FiscalDocType.NormalRefund` rows, queued by `AutoPushService.QueueRefundsAsync` from (a) posted SAP credit memos (`ORIN`/`RIN1`, full or partial, `CM-<DocEntry>`) whose base invoice is `Signed`, and (b) invoices cancelled after signing (`CXL-<DocEntry>`).
  - `InvoiceMapper.MapCreditMemo` / `MapCancelledInvoice` build the request from `RIN1` or `INV1` lines with the same tax-label, price and total checks as sales; `FiscalisationService.SubmitRefundAsync` sets `ReferentDocumentNumber` from the signed original and sends it. Nothing is sent if the original is not `Signed`.
  - `BuildCancellationRequestAsync`, `SendCancellationAsync` and `SubmitCancellationAsync` are removed. Old `Cancellation`, `CreditNote` and `DebitNote` rows are never sent (they end in `NeedsReview`).
  - Fail-closed: `AutoPush:RefundsEnabled` defaults to `false`. Credit memos with no linked invoice are `Skipped` (`NO_BASE_INVOICE`); mixed-base credit memos and "cancelled and also credited" invoices go to `NeedsReview`.
  - Refund emails use `InvoiceRefundEmail.html` (see README section 8).
- **Still to verify before this can be closed (sandbox, then ERS in writing):**
  1. A partial credit memo and a full cancellation each return `200` / `NR` and the receipt references the original SDC number (README tests 14 and 15).
  2. Positive amounts are accepted on a refund (the simple sandbox payload worked; confirm with real multi-line, multi-VAT-rate data).
  3. Payment type: the placeholder `Other` is accepted, and what ERS expects on a refund (for example the original payment type).
  4. `referentDocumentDT`: left empty (the sandbox test passed); confirm production does not require it.
  5. Whether refunding a whole signed invoice with an `NR` is the accepted treatment for an invoice cancelled in SAP, and whether ERS limits refund totals (see KB-18).
  6. That the lines used for a cancellation (the original invoice lines) are what ERS expects.
- **Until closed:** keep `AutoPush:RefundsEnabled=false` in production.

### KB-02: SDC lookup route is unconfirmed
- **Where:** `SdcClient.LookupAsync` (`GET v4/invoices/{requestId}`), used by `PendingRecoveryWorker`, `RecoverPendingAsync` and `RecoverOneAsync` (admin "Re-check").
- **What happens:** in the sandbox the lookup returned `null` for an invoice that had been signed. If that holds, every invoice that times out stays `Pending` forever, and "Re-check" cannot resolve it. With auto-push every timeout lands here.
- **Fix / verify:** confirm the route and response shape in the Developer Portal. In the DevSDC, force a timeout on a real request and confirm that recovery finds the signed invoice. Until then, long-lived `Pending` rows need a manual check in the ERS/SDC portal.

---

## High

### KB-03: Recovered "not found" rows are never retried by auto-push
- **Where:** `FiscalisationService.RecoverPendingAsync`, `NotFound` branch.
- **What happens:** the row is set to `Failed` but `NextAttemptAt` stays empty. `AutoPushService.ProcessDueAsync` only picks rows with `NextAttemptAt` set, so these rows sit as `Failed` and nothing retries them. (README step 4b was never applied. `RecoverOneAsync` already has the line.)
- **Fix:**
```csharp
row.Status = FiscalStatus.Failed;
row.ErrorMessage = "Recovered: SDC has no record of this RequestId. Safe to resend.";
if (row.DocType == FiscalDocType.NormalSale) row.NextAttemptAt = DateTime.UtcNow;   // add this line
```
Operators can use Retry in the admin UI as a workaround.

### KB-04: Unreadable recovery answer leaves the row Pending silently
- **Where:** `RecoverPendingAsync`, `Found` branch when the response cannot be parsed.
- **What happens:** the row stays `Pending` (re-checked every sweep, logging each time) with a `NextAttemptAt` that nothing reads. Nobody is alerted.
- **Fix:** set `row.Status = FiscalStatus.NeedsReview`, keep `ResponseJson = body` and the error message, and remove the `NextAttemptAt` assignment. The admin API already treats such a row as "may be signed: check manually, do not retry or skip" (this is what `RecoverOneAsync` does).

### KB-05: Two ways in for EMA invoices, and different RequestId formats
- **What happens:** EMA can call `POST /api/fiscal/invoices`, and auto-push also fiscalises the same EMA invoices from SAP. The unique index on (`SourceSystem`, `SourceReference`, `DocType`) prevents two fiscal rows, but the RequestId formats differ: the README says `EMA-<ref>`, while `AutoPushService` creates `INV-<DocEntry>` for sales (refund rows use `CM-<DocEntry>` and `CXL-<DocEntry>`).
- **Risks:** it is unclear which RequestId ends up stored when both paths touch one invoice, and the SDC lookup uses the stored RequestId. The EMA payload (real cashier, payment type, date) also differs from what auto-push builds from SAP.
- **Decision needed:** should EMA stop calling the push API once auto-push is live? Then confirm (a) which RequestId `SubmitSaleAsync` writes for a queued row, and (b) that recovery looks up the same value.

### KB-06: An email can go out before a later cancellation
- **Where:** `InvoiceEmailService.EnqueueSignedAsync`.
- **What happens:** the email is queued the moment the invoice is signed and sent within one sweep (about a minute). A cancellation made later cannot stop an email that has already left. (The check that skips emails for invoices already cancelled **is** fixed in the delivered `InvoiceEmailService.cs`; confirm that version is deployed.)
- **Fix:** add `Email:HoldMinutes` (for example 15 to 30) and set `NextAttemptAt = now.AddMinutes(HoldMinutes)` when queueing. (Refund emails are queued the same way and would use the same hold.)

---

## Medium

### KB-07: Auto-push worker does not guard a missing `StartFromDate`
`InvoiceEmailWorker` logs a critical message and exits when `AutoPush:StartFromDate` is empty. `AutoPushService.StartFrom` does `_opt.StartFromDate!.Value`, so with no date every sweep throws `InvalidOperationException` and logs an error each interval. Nothing is sent (safe), but it is noisy and unlike the documented behaviour. **Fix:** add the same guard at the top of `AutoPushWorker.ExecuteAsync`.

### KB-08: `AutoPush:Enabled` defaults to true when the key is missing
`AutoPushWorker` reads `cfg.GetValue("AutoPush:Enabled", true)`. For a worker that submits tax documents the safe default is `false`. **Fix:** change the default to `false`, or read `IOptions<AutoPushOptions>`. Always set the value explicitly in production.

### KB-09: Invoices older than `LookbackDays` are never picked up
Discovery looks at `max(StartFromDate, today - LookbackDays)`. If the API or auto-push is down for longer than `LookbackDays` (default 3), invoices created in the gap never get a fiscal row and nothing alerts anyone. **Mitigation:** after any long outage, temporarily raise `LookbackDays`. **Fix:** a daily reconciliation check (SAP invoices since `StartFromDate` with no `FiscalInvoices` row) shown on the dashboard.

### KB-10: Duplicate `DocNum` leaves an invoice in `NeedsReview`
`SubmitSaleAsync(int docNum)` resolves the invoice by `DocNum` and refuses ambiguous matches (safe). `DocNum` can repeat across SAP document series, so such an invoice becomes `NeedsReview` (`MAPPING`) permanently. **Fix:** add an overload that takes `DocEntry` and use it from auto-push, where the row already holds `SapDocEntry`.

### KB-15: LDAP package and version compatibility
The project referenced both `Novell.Directory.Ldap` 2.2.1 and `Novell.Directory.Ldap.NETStandard` 4.1.0, causing duplicate-type errors. `AdminAuth.cs` was written against the 3.6.0 API of the NETStandard package. **To do:** remove the old package, then confirm `Connect`, `Bind`, `Search`, `UserDefinedServerCertValidationDelegate` and `LdapException.InvalidCredentials` compile and behave correctly on the version you keep (pin 3.6.0 if 4.x differs), and test a real sign-in against the domain controller.

### KB-16: Hardening tasks
- Login throttle is in memory: it resets on restart and is per username.
- JWT lifetime is 8 hours with no revocation; the token is held in the browser. There is a single admin role (no read-only role).
- The Graph app permission `Mail.Send` should be limited to the invoices mailbox with an Exchange Application Access Policy.
- No rate limiting on `/api/fiscal/*` or `/api/admin/*` (also listed as not covered in the README).
- Use a read-only SQL login for SAP.

---

### KB-18: No cap on total refunds against one invoice
- **Where:** `FiscalisationService.SubmitRefundAsync`.
- **What happens:** each credit memo is refunded on its own. Nothing checks that the sum of signed refunds against an invoice stays within the invoice total (a data-entry mistake in SAP, such as two credit memos for the same goods, would be fiscalised twice). `FiscalInvoices` has no column linking a refund to its original.
- **Fix:** add a `ReferentSourceReference` (or original `FiscalInvoice` id) column to refund rows, and before sending compare `sum(signed refunds) + this refund` with the original `TotalAmount`; fail into `NeedsReview` above it. Confirm with ERS whether the SDC enforces a limit itself (KB-01, point 5).

### KB-19: Refund rows cannot be retried or skipped from the admin UI
- **Where:** `AdminService` retry/skip, which apply only to EMA `NormalSale` rows (README 9.1). Not re-checked against the delivered `AdminService.cs`.
- **What happens:** a refund in `NeedsReview` or `Failed` has no UI action. The dashboard `docType` filter lists them, but an operator needs a database edit.
- **Fix:** allow `NormalRefund` in retry and skip (same safety rule: a `NeedsReview` row holding an unreadable SDC response stays neither retryable nor skippable), and show the original invoice on the refund detail.

### KB-20: Credit memos wait silently when the invoice is not signed, and expire
- **Where:** `AutoPushService.QueueCreditMemosAsync`.
- **What happens:** a credit memo is queued only once its base invoice has a `Signed` `NormalSale` row. If the invoice is stuck, `Skipped` or `NeedsReview`, or was never fiscalised (older than `StartFromDate`), the credit memo never gets a row and nothing says so. A credit memo older than `CancellationLookbackDays` (default 30) when its invoice finally signs is never queued.
- **Mitigation:** after a long outage, raise `CancellationLookbackDays` temporarily. **Fix:** include these in the daily reconciliation proposed under KB-09 (credit memos since `StartFromDate` with no refund row and a signed invoice).

### KB-21: A reversed credit memo or cancellation is not handled
- **Where:** `AutoPushService`, `InvoiceEmailService`.
- **What happens:** if a credit memo (or a cancellation) is cancelled in SAP after its refund was already signed, nothing is sent to the SDC and the refund stands in ERS. If an invoice is credited and later cancelled, the second case is guarded (`NeedsReview`), but the first is not detected. A pending refund email is also still sent.
- **Fix:** detect `ORIN.Canceled = 'Y'` for signed `CM-` rows, flag them `NeedsReview` with a clear message, and decide with ERS how to reverse a refund.

## Low

### KB-11: Auto-push interval defaults differ and have no minimum
`AutoPushWorker` reads `AutoPush:IntervalSeconds` directly from `IConfiguration` with a default of 60, while `AutoPushOptions` says 30. A value of 0 makes `PeriodicTimer` throw at startup. The email worker clamps to a minimum of 10 s. **Fix:** use `IOptions<AutoPushOptions>` and `Math.Max(10, ...)`, as the email worker does.

### KB-12: Time zones
`DateTime.Today` / `DateTime.Now` use the server's zone (UTC on most Linux servers; Eswatini is UTC+2), and `InvoiceEmailService` hard-codes `+2` for `StartFromDate`. The 3-day lookback hides the first; the second is deliberate but not configurable. `Email:TimeZoneId` defaults to the Windows id "South Africa Standard Time", which only resolves on Linux when ICU is installed. **Fix / verify:** use `Africa/Mbabane` (or `Africa/Johannesburg`) and confirm it resolves on the server.

### KB-13: Email resend overwrites the outbox row
There is one outbox row per invoice, so a resend clears `SentAt`, `ToAddress` and `MessageId`. Their previous values are kept only in the audit log (`Details` JSON). **Fix:** add an `EmailAttempt` table (outbox id, time, recipient, result, error, triggered by) if per-attempt history is needed.

### KB-14: At-least-once email delivery (by design)
If Graph accepts a message but the database save then fails, the row is marked `Failed` and the customer receives the email again. A "Sending" state would make it at-most-once instead (risking a missed email). Accepted trade-off unless the business decides otherwise.

### KB-22: Refund edge cases left to a person
- **Mixed or multiple base invoices:** a credit memo whose lines come from different invoices, or only partly from an invoice, goes to `NeedsReview` ("not based on one single A/R invoice"). It may be a real refund needing one receipt per invoice; decide with accounting. A credit memo with no invoice link at all is `Skipped` (`NO_BASE_INVOICE`), not flagged.
- **Cashier:** a refund shows the SAP user who posted the credit memo (the EMA audit table is keyed by invoice, not credit memo), falling back to `TaxLabels:DefaultCashier`. Confirm this is acceptable to ERS and finance.

### KB-17: Not built yet
Email preview endpoint (needs the mail record's body field from `InvoiceEmailRenderer`); a refunds view in the UI and retry/skip for refund rows (KB-19); an embedded (CID) company logo, because `Email:LogoUrl` only links an image and some mail clients block it until the reader allows pictures; the admin UI itself; `AdminController` has no unit or integration tests.

---

## Resolved in this delivery (verify when deploying)

| ID | Item | Resolution |
|---|---|---|
| R-1 | Email could be sent for an invoice cancelled after signing | `InvoiceEmailService.SendOneAsync` checks SAP `Canceled` and any `Cancellation` row, and marks the email `Skipped` |
| R-2 | No-address customers burned all email attempts (about 4 days) then `GaveUp` | New `NoAddress` status, no attempt used, SAP re-checked every 4 hours |
| R-3 | Worker class name mismatch (`FiscalAutoPushWorker` in the old README vs `AutoPushWorker` in the code) | README now uses `AutoPushWorker`; confirm `Program.cs` registers that name |
| R-4 | Old README listed an `Ocrd` DbSet | Not needed: the recipient comes from `Oinv.Email`. Removed from the setup steps |
| R-5 | Duplicate `LdapException` / `LdapReferralException` build errors | Remove the older `Novell.Directory.Ldap` package (see KB-15) |
| R-6 | `OverrideToAddress` / `EmailStatus.NoAddress` not found | README section 13.2 adds them to the model; run `Sql/01_admin_tables.sql` |
| R-7 | Cancellation request was an incomplete stub | Replaced by `SubmitRefundAsync` (Normal + Refund referencing the signed invoice); old methods removed (see KB-01, which stays open until ERS confirms) |
| R-8 | Credit memos not linked to an invoice would have shown as failures | Now `Skipped` with `ErrorCode = NO_BASE_INVOICE` |
| R-9 | Sale-email "cancelled after signing" check relied on the old `Cancellation` row | Now checks the `CXL-<DocEntry>` `NormalRefund` row (and SAP `Canceled`) |
| R-10 | No refund email template | `InvoiceRefundEmail.html`; renderer and email service handle `NormalRefund` rows |