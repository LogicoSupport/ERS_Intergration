# ERS Fiscalisation API

Middleware between Logico's invoicing systems (EMA on SAP Business One, and Macmobile) and the Eswatini Revenue Service (ERS) Sales Data Controller (SDC).

| | |
|---|---|
| Project / assembly | `ERS_Intergration` (spelling as in the code base) |
| Runtime | ASP.NET Core, Kestrel behind nginx, systemd on Linux |
| Databases | PostgreSQL (fiscal data), SAP Business One SQL database (read-only) |
| External services | ERS SDC (sign / look up invoices), Microsoft Graph (send mail), Active Directory over LDAPS (admin sign-in) |
| Status | Release candidate, submitted for production review (see section 20) |

---

## 1. Purpose and scope

Every sale must be signed by the SDC before the customer receives the invoice. This service does four jobs:

1. **Push API.** EMA and Macmobile call `POST /api/fiscal/invoices` with a finished invoice. The API validates it, has the SDC sign it, stores the result and returns the SDC number, verification URL, QR code and receipt text.
2. **Auto-push.** A background worker discovers new EMA invoices in SAP, fiscalises them with retries and backoff, and sends refunds (SAP credit memos and invoices cancelled after signing) to the SDC as Normal Refund receipts.
3. **Invoice email.** A second background worker emails the signed invoice (or refund receipt) to the customer through Microsoft Graph.
4. **Admin API.** An authenticated API for a management UI: see what is queued, pending, failed or stuck, retry or skip invoices, resend emails (optionally to a corrected address), pause the workers, and review an audit trail. No code change, restart or manual database edit is needed for day-to-day operation.

The push endpoint does **not** read SAP: it trusts the payload after arithmetic checks. Auto-push and the legacy manual endpoint **do** read SAP.

---

## 2. Architecture

```
 EMA / Macmobile --HTTPS + X-Api-Key--> nginx :443 --> Kestrel 127.0.0.1:5000 (ERS_Intergration)
 Admin UI -------HTTPS + JWT----------^                    |
                                                           |-- FiscalController      /api/fiscal/*   (API key)
 SAP B1 SQL (read-only) <--- AutoPushWorker ---------------|-- AdminController      /api/admin/*    (JWT)
 PostgreSQL (fiscal DB) <--- PendingRecoveryWorker --------|-- AdminAuthController  /api/admin/auth (AD login)
 Microsoft Graph        <--- InvoiceEmailWorker -----------|
 ERS SDC                <--- FiscalisationService ---------'
 Active Directory (LDAPS) <--- LdapAuthService
```

| Component | Role |
|---|---|
| `FiscalController` | Push API for EMA/Macmobile, protected by `ApiKeyFilter`. |
| `FiscalisationService` | The only code that talks to the SDC. Builds requests, takes the SDC lock, stores responses, recovers Pending rows. |
| `PendingRecoveryWorker` | Asks the SDC (read-only) what happened to invoices stuck in Pending. |
| `AutoPushWorker` / `AutoPushService` | Discovers EMA invoices in SAP, queues them, sends them, queues refunds (credit memos and post-signing cancellations). |
| `InvoiceEmailWorker` / `InvoiceEmailService` | Queues an email per signed invoice or refund and sends it. Runs separately so a slow mail server can never delay fiscalisation. |
| `AdminController` / `AdminService` | Operations API. |
| `AdminAuthController` / `LdapAuthService` / `TokenService` | AD sign-in, JWT issue. |
| `RuntimeSettings` | Pause switches and worker heartbeats stored in the database. |

**Design constraint: run exactly one instance.** The SDC lock is an in-process semaphore, so two instances could send to the SDC at the same time.

---

## 3. Invoice lifecycle

### 3.1 `FiscalStatus` (table `FiscalInvoices`)

| Status | Meaning | Final? |
|---|---|---|
| `Queued` | Found by auto-push; waiting for its settle delay or its turn. | No |
| `Pending` | Sent to the SDC but no answer (timeout, dropped connection). It may already be signed: never resend. `PendingRecoveryWorker` checks the SDC first. | No |
| `Signed` | The SDC signed it. QR code and journal are stored. | Yes |
| `Failed` | The SDC refused it, or confirmed it never received it. Safe to resend; auto-push retries with backoff. | No |
| `Skipped` | Cancelled in SAP before it was sent (`CANCELLED_BEFORE_SEND`), a credit memo not linked to any invoice so there is nothing to refund (`NO_BASE_INVOICE`), or skipped by an operator (`MANUAL_SKIP`). Never sent to the SDC. | Yes |
| `NeedsReview` | Auto-push gave up (max attempts, or bad data such as a missing tax label), or a recovery response could not be read. A person must look. | No |

```
 SAP invoice found --> Queued --(settle delay)--> send to SDC --> Signed
                          |                           |-- no answer --> Pending --recovery--> Signed
                          |                           |                                  |--> Failed (SDC has no record)
                          |                           |                                  '--> NeedsReview (answer unreadable)
                          |                           '-- refused ----> Failed --backoff--> Queued/sent again --> ... --> NeedsReview
                          '-- cancelled in SAP before sending --> Skipped
 Signed, then credited or cancelled in SAP --> a NormalRefund row is queued (see 7.4)
```

### 3.2 `FiscalDocType`
`NormalSale` (all sales) and `NormalRefund` (all refunds: SAP credit memos and invoices cancelled after signing; sent as `invoiceType="Normal"`, `transactionType="Refund"`, which the SDC issues as an `NR` receipt referencing the original signed invoice). `Cancellation`, `DebitNote` and `CreditNote` are reserved and **never sent**: sandbox `v4/invoices` rejected those `invoiceType` values with code `2805`. A row of one of those types (for example an old `Cancellation` row) ends in `NeedsReview` instead of being sent.

### 3.3 `EmailStatus` (table `EmailOutbox`)

| Status | Meaning |
|---|---|
| `Pending` | Waiting to be sent. |
| `Sent` | Handed to Microsoft Graph successfully. |
| `Failed` | Will be retried with backoff. |
| `GaveUp` | Reached `MaxAttempts`. Resend from the admin UI. |
| `Skipped` | Not sent because the invoice was cancelled. |
| `NoAddress` | No valid customer address (SAP empty and no override). Does not use up attempts; SAP is re-checked every 4 hours. |

---

## 4. Authentication

There are two separate mechanisms. The `*` API key is never used by the admin UI.

### 4.1 Push API: API keys

Every `/api/fiscal/*` request needs `X-Api-Key: <key>`. Each caller (EMA, each Macmobile user) gets its **own** key, locked to one source system:

| Key name (example) | SourceSystem | Can act on |
|---|---|---|
| EMA | EMA | EMA invoices only |
| Macmobile-A, Macmobile-B | MACMOBILE | MACMOBILE invoices only |
| Shared (dev only) | `*` | anything. Never in production. |

| Status | Meaning |
|---|---|
| 401 | Key missing or not recognised. |
| 403 | Valid key, but not allowed to act on this `sourceSystem`. |

If no keys are configured every request returns 401 (fail closed). Keys are compared by SHA-256 hash with a constant-time comparison and are never logged. One key per caller means a leaked key can be revoked without breaking the others, and every call can be traced to a caller.

### 4.2 Admin API: AD (LDAP) sign-in and JWT

1. The UI posts `{username, password}` to `POST /api/admin/auth/login`.
2. The API binds to Active Directory over **LDAPS (636)** as `username@UpnSuffix`, then checks that the user is a member (nested groups count) of the group in `Ldap:RequiredGroupDn`. No group configured = nobody can sign in.
3. On success it returns an HS256 **JWT** (default 8 hours) carrying the username and display name. All `/api/admin/*` calls send `Authorization: Bearer <token>`.

Controls: an empty password is rejected (an empty LDAP bind would otherwise be an anonymous bind); usernames are validated against `[A-Za-z0-9._-]{1,64}` (domain prefix or suffix is stripped) and LDAP filter values are escaped; 5 failed attempts for a username lock it for 5 minutes; failures never reveal whether the password or the group membership was the problem. Passwords are never logged.

---

## 5. Push API reference

Base route: `/api/fiscal`. Headers: `X-Api-Key`, `Content-Type: application/json`.

### 5.1 Flow

1. The caller saves the invoice in its own system and gets its unique number.
2. The caller calls `POST /api/fiscal/invoices` with the lines, VAT groups, cashier and payments.
3. The API maps VAT groups to SDC tax labels, sends the invoice to the SDC and stores the result in `FiscalInvoices`.
4. The caller prints the invoice with the SDC number and QR code. **Do not print unless the call returned 200.**

Macmobile later pushes its invoices to EMA for reporting. EMA must never call this API for those invoices.

### 5.2 Source reference (idempotency key)

| SourceSystem | SourceReference |
|---|---|
| EMA | SAP **DocEntry** (not DocNum) |
| MACMOBILE | Macmobile invoice number (`U_MacmobileInv`), unique across devices and across all Macmobile callers |

`SourceSystem + SourceReference + DocType` is unique. Calling again returns the stored result and never fiscalises twice, so retries after a lost response are safe. This also guarantees one fiscal row per EMA invoice whether the push API or auto-push reaches it first.

### 5.3 `POST /api/fiscal/invoices`

```json
{
  "sourceSystem": "MACMOBILE",
  "sourceReference": "MM100234",
  "cashier": "jdlamini",
  "invoiceDate": "2026-10-14T09:22:00",
  "invoiceTotal": 230.00,
  "payments": [ { "paymentType": "Cash", "amount": 230.00 } ],
  "lines": [
    {
      "itemCode": "UNIPCS69606823", "description": "Lifebuoy Toilet Soap", "unit": "Cases",
      "quantity": 2, "unitPrice": 100.00, "lineTotal": 200.00, "lineTotalInclVat": 230.00, "vatGroup": "S1"
    }
  ]
}
```

Rules: `unitPrice` is after line discount and excludes VAT; `lineTotal` excludes VAT and `lineTotalInclVat` includes it; `invoiceDate` is a full date and time; `paymentType` is one of Cash, Card, Check, WireTransfer, Voucher, MobileMoney, Other; payments must add up to the sum of `lineTotalInclVat`; `invoiceTotal` is optional but must match the lines if sent; `vatGroup` must exist in `TaxLabels` (callers never send SDC tax labels).

Success (200):

```json
{
  "requestId": "MM-MM100234", "sourceSystem": "MACMOBILE", "sourceReference": "MM100234",
  "sdcInvoiceNumber": "35VXGCP6-35VXGCP6-16", "sdcDateTime": "2026-10-14T09:22:36+00:00",
  "invoiceCounter": "16/16NS", "verificationUrl": "https://...",
  "verificationQrCode": "R0lGODlh...", "journal": "============ FISCAL INVOICE ============ ...",
  "totalAmount": 230.00, "totalTax": 30.00
}
```

`verificationQrCode` is a base64 **GIF image**, not text (use `data:image/gif;base64,...`). Minimum print size is about 42 x 42 mm. The invoice must show the SDC invoice number.

| Status | Meaning |
|---|---|
| 200 | Signed. Safe to print. |
| 400 | Invalid payload (arithmetic, unknown VAT group, bad payment type). Fix and resend. |
| 401 / 403 | Missing/invalid key, or key not allowed for this source system. |
| 409 | Pending (SDC did not answer, outcome unknown) or already being processed. Do not print. Retry the same call later. |
| 502 | SDC rejected or unreachable. Do not print. The same call may be retried. |
| 500 | Unexpected error. |

### 5.4 `GET /api/fiscal/invoices/{sourceSystem}/{sourceReference}`
Stored result, for reprints. Same body as 200 above. 404 if not found; 409 with the current status if it exists but is not signed.

### 5.5 `POST /api/fiscal/invoices/{docNum}` (legacy, EMA)
Reads the invoice from SAP by DocNum, no body, EMA or `*` key. Uses placeholders (cashier "Test Cashier", date = now, payment "Other"): **for testing only**. Auto-push calls the same service method.

---

## 6. Pending invoices and recovery

If the SDC does not answer in time the invoice is stored as **Pending**. The outcome is unknown. While Pending, repeating the call returns 409 and does not resend, and callers must not print.

`PendingRecoveryWorker` sweeps Pending rows older than `Recovery:MinAgeSeconds` and asks the SDC for the result using the row's `RequestId` (a read-only GET that never sends invoices):

| SDC answer | Action |
|---|---|
| Has the invoice | Copies the signed result into the row and marks it **Signed**. |
| Has no record | Marks the row **Failed** ("safe to resend"). |
| Unreachable, empty or unreadable | Leaves the row Pending; tries again next sweep. |

An empty or `null` SDC answer is "cannot tell", never "not found", because the latter could cause a duplicate fiscal invoice. Operators can also trigger a re-check of one row from the admin UI (`POST /api/admin/invoices/{id}/recheck`), which runs the same logic under the same SDC lock.

> **Verify before relying on this:** the SDC lookup route (`GET v4/invoices/{requestId}`) must be confirmed against the Developer Portal. In the sandbox it returned `null` for an invoice that had been signed. Until confirmed, treat long-lived Pending rows as needing a manual check in the ERS/SDC portal.

---

## 7. Auto-push (EMA invoices from SAP)

`AutoPushWorker` runs `AutoPushService.RunOnceAsync` every `AutoPush:IntervalSeconds`. One sweep:

### 7.1 Queue new invoices
SAP `OINV` rows with `CreateDate >= max(StartFromDate, today - LookbackDays)` and `Canceled = 'N'` (this also excludes SAP's own cancellation documents, which carry `'C'`) that have no `FiscalInvoices` row get a `Queued` row: `SourceSystem=EMA`, `SourceReference=DocEntry`, `RequestId=INV-<DocEntry>`, due in `SettleMinutes`. The settle delay stops quick cashier cancellations from being fiscalised.

### 7.2 Send what is due
Rows with `SourceSystem=EMA`, `NextAttemptAt <= now` and status `Queued` or `Failed` (oldest first, up to `BatchSize`). For each row SAP is checked again: if the sale (or the credit memo, for a refund) was cancelled in the meantime the row becomes `Skipped` (`CANCELLED_BEFORE_SEND`) and nothing is sent. Otherwise `FiscalisationService.SubmitSaleAsync` (sales) or `SubmitRefundAsync` (refunds) does the SDC call, locking and response handling.

| Result | What happens |
|---|---|
| `Signed` | Done. |
| `Pending` | `NextAttemptAt` cleared; `PendingRecoveryWorker` owns it from here. |
| SDC refused (`Failed`) | `ErrorCode=SDC_REJECTED`; retry after 1, 5, 15, 60, 240 minutes (capped at 240); at `MaxAttempts` the row becomes `NeedsReview`. |
| Bad SAP/mapping data | `ErrorCode=MAPPING` (e.g. missing tax label). Same retry and `NeedsReview` rules. |
| Anything else | `ErrorCode=UNEXPECTED`. Same rules. |

After `MaxConsecutiveFailures` SDC-side failures in a row the sweep stops early (the SDC is probably down) and tries again on the next sweep. Mapping errors do not count towards this. A concurrency conflict with the recovery worker is ignored: the other worker wins.

Error bookkeeping uses a conditional bulk update so it can never overwrite a row the recovery worker has just moved to `Signed`.

### 7.3 Pending rows are not retried by auto-push
Only `Queued` and `Failed` rows are sent. A `Pending` row is never resent, because it may already be signed.

### 7.4 Refunds: credit memos and cancellations after signing

Refunds are **off** unless `AutoPush:RefundsEnabled` is `true` (default `false`, so nothing refund-related can reach the SDC by accident). In SAP, cancelling an invoice and crediting an invoice are different: a cancellation sets `OINV.Canceled = 'Y'` and always covers the whole invoice, while a credit memo (`ORIN` / `RIN1`) can credit all or part of it and leaves the invoice un-cancelled. So refunds come from two sources, both stored as `DocType = NormalRefund`:

| Source | Found by | `SourceReference` = `RequestId` | `SapObjType` | Due |
|---|---|---|---|---|
| Credit memo (full or partial) | `ORIN.Canceled = 'N'` and `CreateDate >= max(StartFromDate, today - CancellationLookbackDays)`, whose lines (`RIN1.BaseType = 13`, `BaseEntry`) point at an invoice with a `Signed` `NormalSale` row | `CM-<ORIN.DocEntry>` | 14 | after `SettleMinutes` |
| Invoice cancelled after signing | `OINV.Canceled = 'Y'` and `UpdateDate >= max(StartFromDate, today - CancellationLookbackDays)`, with a `Signed` `NormalSale` row and no refund row yet | `CXL-<OINV.DocEntry>` | 13 | immediately |

A credit memo whose base invoice is not signed (yet) is not queued; it is picked up on a later sweep once the invoice is signed, as long as it is still inside the lookback window. A credit memo with no single base invoice is queued straight away so it can be classified (below).

**Before sending**
- Credit memo cancelled in SAP in the meantime: `Skipped` (`CANCELLED_BEFORE_SEND`).
- Credit memo with no line copied from an A/R invoice (a price adjustment, goodwill credit, credit for an old invoice): `Skipped` with `ErrorCode = NO_BASE_INVOICE`. There is nothing in ERS to refund against, and it is not an error, so it is kept out of the failure counts. If accounting decides such a credit needs a fiscal document, it must be handled by hand in the ERS portal.
- Credit memo whose lines come from different invoices, or only some lines from an invoice: `NeedsReview` (`MAPPING`, "not based on one single A/R invoice"). A person decides.
- Invoice cancelled in SAP that also has a live credit memo against it: `NeedsReview` (refunding both would refund twice).

**What is sent** (`InvoiceMapper.MapCreditMemo` / `MapCancelledInvoice`, then `FiscalisationService.SubmitRefundAsync`)
- `InvoiceType = Normal`, `TransactionType = Refund`, and `ReferentDocumentNumber` = the `SdcInvoiceNumber` of the signed original. Nothing is sent unless that original is `Signed`.
- Lines: `RIN1` for a credit memo (so a partial credit refunds only the credited lines); the original invoice lines (`INV1`) for a cancellation. Same price, VAT and tax-label checks as sales. Amounts are positive.
- Payment: one `Other` payment equal to the total (placeholder, as for sales). B2B buyer details are copied from the SAP document.
- Cashier: the SAP user who posted the document (the EMA audit table is keyed by invoice, not credit memo), else `TaxLabels:DefaultCashier`, else `MacMobile`.
- `InvoiceNumber` is `CM-<DocNum>` or `CXL-<DocNum>`; the issue time is the time of sending.

Results are handled exactly like sales (7.2): `Signed`, `Pending` (recovery worker), refused (`Failed`, backoff, then `NeedsReview`). Recovery of a `Pending` refund uses the same `RequestId` lookup (see section 6 and KB-02).

**Not guarded yet:** the total of all refunds against one invoice is not compared with the invoice total (KB-18). Refund rows cannot be retried or skipped from the admin UI yet (KB-19). See `Known_bugs.md` (KB-01) for what is still to be confirmed with ERS.

---

## 8. Invoice email

`InvoiceEmailWorker` runs every `Email:IntervalSeconds` (minimum 10). It refuses to start if `Email:Enabled` is false or `AutoPush:StartFromDate` is empty.

**Queueing.** Every `Signed` EMA `NormalSale` or `NormalRefund` with `SdcDateTime >= StartFromDate` (midnight Eswatini time) gets exactly one `EmailOutbox` row (unique on source system, reference and doc type), oldest first, up to 200 per sweep.

**Sending.** Rows in `Pending`, `Failed` or `NoAddress` that are due, up to `Email:BatchSize` per sweep. For each row:

1. The fiscal row must be `Signed`.
2. **Cancelled invoices are never emailed.** For a sale: if SAP shows the invoice as cancelled (`Canceled <> 'N'`) or its `CXL-` refund row exists, the email is marked `Skipped`. A refund email is not subject to this check (the cancellation is the reason for it); instead the signed original invoice must be found, and the refund is sent to that invoice's customer.
3. **Recipient:** an `OverrideToAddress` entered in the admin UI wins; otherwise the SAP invoice e-mail (`OINV.E_Mail`; for a refund, the address on the original invoice), split on `; , space` and newlines, validated and de-duplicated.
4. No recipient (and not in test mode) = `NoAddress`: no attempt is used up; SAP is checked again after 4 hours, so addresses added later by MasterData are picked up.
5. **Test mode** (`Email:RedirectAllTo` set): everything goes to that one address, with the subject prefixed `[TEST for <intended recipients>]`.
6. The message is rendered from `Templates/InvoiceEmail.html` (sales) or `Templates/InvoiceRefundEmail.html` (refunds: "Refund receipt" wording, amber accent, shows the original invoice and the reason) and sent with Microsoft Graph (application permission `Mail.Send`) from `Email:SenderEmail`, optionally blind-copied to `Email:BccAddress`.
7. Success: `Sent`, with `SentAt`, `ToAddress` and Graph `MessageId`.

**Failures.** Attempts increase; retry after 5, 30, 120, 360, 720, then 1440 minutes; after `MaxAttempts` (default 8) the row is `GaveUp`.

**Delivery is at-least-once.** If Graph accepts the message but the database save then fails, the customer could receive it twice.

---

## 9. Admin API reference

All endpoints except login need `Authorization: Bearer <token>`. Every action returns `{ status, message, data }`; the UI shows `message`.

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/admin/auth/login` | `{username,password}` returns `{token, expiresUtc, user}` |
| GET | `/api/admin/auth/me` | Current user |
| GET | `/api/admin/dashboard` | Counts per invoice and email status; oldest Queued/Pending; last signed; signed in last 24 h; state of both workers (`running`, `paused`, `stalled`, `off`); email test mode and `RedirectAllTo`; `StartFromDate`; test limits |
| PUT | `/api/admin/controls` | `{autoPushPaused?, emailPaused?}` |
| GET | `/api/admin/invoices` | Paged list. Filters: `status, docType, q, from, to, page, pageSize` (max 100). `q` matches DocNum, reference, SDC number, request id or customer name |
| GET | `/api/admin/invoices/{id}` | Detail: request/response JSON, journal, QR, linked email |
| POST | `/api/admin/invoices/{id}/retry` | `Failed`/`NeedsReview` back to `Queued` |
| POST | `/api/admin/invoices/{id}/skip` | `{reason}` (required) |
| POST | `/api/admin/invoices/{id}/recheck` | `Pending`: ask the SDC now |
| GET | `/api/admin/emails` | Paged list. Filters: `status, q, page, pageSize` |
| GET | `/api/admin/emails/{id}` | Detail incl. the address SAP currently holds |
| POST | `/api/admin/emails/{id}/resend` | `{toAddress?, clearOverride?, confirmSent?}` |
| POST | `/api/admin/emails/resend-bulk` | `{ids:[...]}` (max 200) |
| GET | `/api/admin/audit` | Who did what, newest first |

Each invoice and email carries server-computed flags (`canRetry`, `canSkip`, `canRecheck`, `canResend`) and a plain-English `hint`; the UI only has to obey them.

### 9.1 Rules the server enforces
- **Retry / skip** apply only to EMA `NormalSale` rows (refund rows are not covered yet, see KB-19). Retry sets `Queued`, `Attempts=0`, due now. Skip needs a reason and sets `Skipped` / `MANUAL_SKIP`. A `NeedsReview` row that holds an unreadable SDC response is **neither retried nor skipped**: the SDC may have signed it and it needs a manual check.
- **Re-check** applies only to `Pending`. If the SDC has no record the row becomes `Failed` and is queued for resend; if it has one the signed result is stored.
- **Resend email:** not allowed for `Skipped`; a `Sent` email needs `confirmSent=true`; an address is validated before it is stored; attempts reset; `SentAt`, `ToAddress`, `MessageId` are cleared (their previous values are kept in the audit log).
- **Bulk resend** touches only `Failed`, `GaveUp` and `NoAddress`, never `Sent` or `Skipped`.
- **Concurrency:** if a worker changes a row while an operator is editing it, the operator gets a 409 and must refresh.

### 9.2 Pause, heartbeat and worker state
Both workers write a heartbeat each sweep (even while paused) and check the pause switch before working. The dashboard reports `paused` when the switch is on, `stalled` when no heartbeat arrived for `max(120 s, 4 x interval)`, and `off` when the worker has never written one (disabled in settings). Pause and resume take effect on the next sweep, with no restart.

### 9.3 Audit log
Every manual action (retry, skip, recheck, resend, bulk resend, pause/resume) writes an `AuditLog` row: time, user, action, target and a JSON snapshot of the state before the change.

---

## 10. Data model

| Table | Purpose | Notes |
|---|---|---|
| `FiscalInvoices` | One row per fiscal document | Unique: (`SourceSystem`,`SourceReference`,`DocType`) and `RequestId`. Index on (`Status`,`NextAttemptAt`). `Status` stored as text. `RequestId` is `EMA-<ref>` / `MM-<ref>` for pushed invoices, `INV-<DocEntry>` for sales created by auto-push and `CM-<DocEntry>` / `CXL-<DocEntry>` for refunds (credit memo / cancelled invoice); max 32 characters (hashed if longer). Raw SDC response kept in `ResponseJson` as the source of truth. `Version` is the optimistic-concurrency token. |
| `EmailOutbox` | One row per emailed invoice | Unique: (`SourceSystem`,`SourceReference`,`DocType`). Index on (`Status`,`NextAttemptAt`). `OverrideToAddress` = address set from the UI. `Version` maps to PostgreSQL `xmin`. |
| `AppSetting` | Pause switches, heartbeats | Key/value. |
| `AuditLog` | Manual actions | Index on `At`. |

Append new enum values at the **end** of an enum so existing stored values never shift.

SAP is accessed read-only through `SapDbContext` (`Oinv`: `DocEntry`, `DocNum`, `CardName`, `Email` (column `E_Mail`), `CreateDate`, `UpdateDate`, `Canceled`), `Inv1` (invoice lines), `Orin` (credit memo header: `DocEntry`, `DocNum`, `Canceled`, `CreateDate`, `UpdateDate`, `UserSign`, `CardName`, `LicTradNum`, `Address`, `DocTotal`) and `Rin1` (credit memo lines: `BaseType`, `BaseEntry`, `BaseLine`, item, quantity, price, `LineTotal`, `GTotal`, `VatGroup`). Use a SQL login with read-only rights.

---

## 11. Configuration reference

Secrets (`Sdc:Pin`, `ApiKeys`, connection strings, `Email:ClientSecret`, `Jwt:Key`) are never committed to git. Development: `dotnet user-secrets set "Key" 'value'` (single quotes). Production: environment variables, where `:` becomes `__` (for example `ApiKeys__0__Key`). Configuration is read at startup: changes need `sudo systemctl restart ers-fiscal` (pause/resume from the UI is the exception).

| Section / key | Default | Notes |
|---|---|---|
| `Sdc:BaseUrl` | none | SDC URL ending in `/api/` (keep the trailing slash). |
| `Sdc:Pin` | none | Secret. |
| `TaxLabels:<VatGroup>` | none | Maps SAP VAT group to SDC tax label, case sensitive; differs per environment. |
| `ApiKeys:N:Name/Key/SourceSystem` | none | One entry per caller. `SourceSystem` is `EMA`, `MACMOBILE` or `*`. |
| `Recovery:IntervalSeconds` / `MinAgeSeconds` | 60 / 120 | Pending-recovery sweep timing. |
| `AutoPush:Enabled` | set explicitly | Master switch for the worker. |
| `AutoPush:StartFromDate` | none | **Required.** Invoices created before this date are never fiscalised or emailed. Empty means nothing is sent. |
| `AutoPush:IntervalSeconds` | 30 (set explicitly) | Sweep interval. |
| `AutoPush:SettleMinutes` | 5 | Delay before a new invoice is sent. |
| `AutoPush:LookbackDays` | 3 | How far back to look for invoices without a fiscal row. |
| `AutoPush:RefundsEnabled` | **false** | Master switch for refunds (7.4). Keep `false` in production until KB-01 is closed. Needs `AutoPush:Enabled=true` as well, because refunds are queued by the same worker. |
| `AutoPush:CancellationLookbackDays` | 30 | How far back to look for post-signing cancellations and for credit memos. |
| `AutoPush:BatchSize` | 50 | Rows per sweep. |
| `AutoPush:MaxAttempts` | 6 | Then `NeedsReview`. |
| `AutoPush:MaxConsecutiveFailures` | 5 | SDC-side failures in a row before a sweep stops. |
| `AutoPush:TestLimit` | 0 | Test only: cap on invoices considered. 0 = no limit. |
| `Email:Enabled` | false | Master switch. |
| `Email:IntervalSeconds` / `BatchSize` / `MaxAttempts` | 60 / 20 / 8 | Interval is at least 10 s. |
| `Email:TenantId` / `ClientId` / `ClientSecret` | none | Entra ID app registration with Graph `Mail.Send` (application). Secret. |
| `Email:SenderEmail` | none | Mailbox the invoices are sent from. |
| `Email:SaveToSentItems` | true | Keep a copy in the sender's Sent Items. |
| `Email:BccAddress` | none | Optional finance archive copy. |
| `Email:RedirectAllTo` | none | **Test mode**: all mail goes here. Clear it to email customers. |
| `Email:TestLimit` | 0 | Test only: cap on total emails ever queued. |
| `Email:CompanyName`, `SupportEmail`, `LogoUrl`, `AccentColor`, `CurrencySymbol`, `TimeZoneId` | "Logico Unlimited PTY LTD", none, none, `#12805c`, `E`, "South Africa Standard Time" | Email appearance. |
| `Ldap:Host` / `Port` / `UseSsl` | none / 636 / true | Keep LDAPS. |
| `Ldap:UpnSuffix` | none | Bind as `user@UpnSuffix`. |
| `Ldap:SearchBase` | none | Where users are searched. |
| `Ldap:RequiredGroupDn` | none | **Required.** Only members may sign in. |
| `Ldap:SkipCertificateValidation` | false | Stop-gap only; install the internal CA instead. |
| `Jwt:Key` | none | **Required**, at least 32 random characters. Secret. The API refuses to start without it. |
| `Jwt:Issuer` / `Audience` / `ExpiryMinutes` | `ERS_Intergration` / `ers-admin-ui` / 480 | |
| `Admin:AllowedOrigins` | none | Origins allowed to call the admin API from a browser. |
| Connection strings | none | PostgreSQL (fiscal DB) and SAP; use the names `Program.cs` reads. |

`Email:LogoUrl` must be an absolute `https://` address reachable from the internet (not an internal server address), and the image should be a white or light PNG on a transparent background about 72 px high: it is shown 36 px high on the dark header. Mail clients such as Outlook may hide linked images until the reader allows pictures; an embedded logo is listed in KB-17. Refund emails use a fixed amber accent colour instead of `Email:AccentColor`.

---

## 12. Source files required

Paths are relative to the project root `ERS_Intergration/`. **New** = added in this release, **Changed** = existing file edited, **Existing** = unchanged but required.

| File | Folder | Status | Purpose |
|---|---|---|---|
| `Program.cs` | root | Changed | Service registration, authentication, CORS, pipeline (section 13.5) |
| `appsettings.json` | root | Changed | New sections (section 11) |
| `ERS_Intergration.csproj` | root | Changed | Packages; copy email template to output (13.1) |
| `AutoPushService.cs` | Services | New (refund update) | Discovery, queueing, sending, refunds |
| `AutoPushWorker.cs` | Services | New | Timer loop for auto-push (+ heartbeat/pause lines, 13.4) |
| `AutoPushOptions.cs` | Services | New | `AutoPushOptions` and `EmailOptions` classes |
| `InvoiceEmailService.cs` | Services | New (refund update) | Outbox queueing (sales and refunds), recipient resolution, sending |
| `InvoiceEmailWorker.cs` | Services | New | Timer loop for email (+ heartbeat/pause lines) |
| `InvoiceEmailRenderer.cs` | Services | New (refund update) | Renders the HTML email and QR; picks the sales or refund template |
| `GraphEmailSender.cs` | Services | New | Microsoft Graph client (token cached, singleton) |
| `CancellationRequestBuilder.cs` | Services | Superseded | Not used any more: refund requests are built by `InvoiceMapper`. Delete the file if it exists in the project |
| `EmailAddressParser.cs` | Services | New | Shared address parsing/validation |
| `RuntimeSettings.cs` | Services | New | Pause switches and heartbeats |
| `AdminService.cs` | Services | New | All admin queries and actions |
| `AdminAuth.cs` | Services | New | `LdapOptions`, `JwtOptions`, `LdapAuthService`, `TokenService`, `LoginThrottle` |
| `FiscalisationService.cs` | Services | Changed | `SubmitRefundAsync` (replaces the cancellation methods), `RecoverPendingAsync`, `SendAsync` |
| `ApiKeyFilter.cs` | Services | Existing | API-key authorisation for `/api/fiscal/*` |
| `PendingRecoveryWorker.cs`, `SdcClient` | Services | Existing | Recovery sweep, SDC HTTP client |
| `InvoiceMapper.cs` | Services | Changed | SAP-to-SDC mapping; adds `MapCreditMemo`, `MapCancelledInvoice`, `SingleInvoiceBase` |
| `FiscalController.cs` | Controllers | Existing | Push API |
| `AdminController.cs` | Controllers | New | `AdminAuthController` and `AdminController` |
| `FiscalInvoice.cs` | Models | Changed | `NextAttemptAt`, `ErrorCode`, enum values |
| `EmailOutbox.cs` | Models | New (+`OverrideToAddress`) | Outbox entity and `EmailStatus` |
| `AdminModels.cs` | Models | New | `AppSetting`, `AuditLog`, DTOs, request/response records |
| `SapRefundEntities.cs` | Models | New | Minimal `Orin` / `Rin1` entities (credit memo header and lines) |
| `FiscalDbContext.cs` | DataContext | Changed | New DbSets and mappings |
| `SapDbContext.cs` | DataContext | Changed | `Oinv` / `Inv1` / `Orin` / `Rin1` fields used (section 10) |
| `InvoiceEmail.html` | Templates | New | Sales email template |
| `InvoiceRefundEmail.html` | Templates | New | Refund email template |
| `01_admin_tables.sql` | Sql | New | Admin tables and `OverrideToAddress` column |

**NuGet packages (new):** `Azure.Identity`, `QRCoder`, `Microsoft.AspNetCore.Authentication.JwtBearer`, `Novell.Directory.Ldap.NETStandard`. Use package versions matching the target framework. Install only `Novell.Directory.Ldap.NETStandard`: if the older `Novell.Directory.Ldap` package is also referenced the compiler reports duplicate types (`dotnet remove package Novell.Directory.Ldap`).

---

## 13. Installation and integration steps

### 13.1 Packages and template
```
dotnet add package Azure.Identity
dotnet add package QRCoder
dotnet add package Microsoft.AspNetCore.Authentication.JwtBearer
dotnet add package Novell.Directory.Ldap.NETStandard
```
```xml
<ItemGroup>
  <None Update="Templates\InvoiceEmail.html">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
  <None Update="Templates\InvoiceRefundEmail.html">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
</ItemGroup>
```

### 13.2 Enums, entities and database
```csharp
enum FiscalStatus  { ..., Queued, Skipped, NeedsReview }                       // append at the end
enum FiscalDocType { NormalSale, NormalRefund, Cancellation, DebitNote, CreditNote }
public enum EmailStatus { Pending = 0, Sent = 1, Failed = 2, GaveUp = 3, Skipped = 4, NoAddress = 5 }

// FiscalInvoice
public DateTime? NextAttemptAt { get; set; }
public string?   ErrorCode     { get; set; }   // MAPPING | SDC_REJECTED | UNEXPECTED | CANCELLED_BEFORE_SEND | NO_BASE_INVOICE | MANUAL_SKIP
// EmailOutbox
public string? OverrideToAddress { get; set; }
```
`FiscalDbContext`:
```csharp
public DbSet<EmailOutbox> EmailOutbox => Set<EmailOutbox>();
public DbSet<AppSetting> AppSettings => Set<AppSetting>();
public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

// OnModelCreating
modelBuilder.Entity<EmailOutbox>(e =>
{
    e.ToTable("EmailOutbox");
    e.Property(x => x.SourceSystem).HasMaxLength(20);
    e.Property(x => x.SourceReference).HasMaxLength(100);
    e.HasIndex(x => new { x.SourceSystem, x.SourceReference, x.DocType }).IsUnique();
    e.HasIndex(x => new { x.Status, x.NextAttemptAt });
    e.Property(x => x.Version).IsRowVersion();          // xmin on PostgreSQL
});
modelBuilder.Entity<FiscalInvoice>().HasIndex(f => new { f.Status, f.NextAttemptAt });
modelBuilder.Entity<AppSetting>(e => { e.ToTable("AppSetting"); e.HasKey(x => x.Key); e.Property(x => x.Key).HasMaxLength(100); });
modelBuilder.Entity<AuditLog>(e => { e.ToTable("AuditLog"); e.HasIndex(x => x.At); });
```
Schema, in this order:
```
dotnet ef migrations add AutoPushAndEmailOutbox --context FiscalDbContext
dotnet ef database update --context FiscalDbContext
psql -d <fiscal db> -f Sql/01_admin_tables.sql      # AppSetting, AuditLog, EmailOutbox.OverrideToAddress (re-runnable)
```
The migration creates `FiscalInvoices.NextAttemptAt` / `ErrorCode`, the indexes and `EmailOutbox`. If the schema is maintained by script instead, apply the equivalent DDL.

**SAP refund entities.** Add `Orin` and `Rin1` (`Models/SapRefundEntities.cs`) and register them in `SapDbContext`, copying property types from the matching `Oinv` / `Inv1` columns:
```csharp
public virtual DbSet<Orin> Orin { get; set; }
public virtual DbSet<Rin1> Rin1 { get; set; }

modelBuilder.Entity<Orin>(e => { e.ToTable("ORIN"); e.HasKey(x => x.DocEntry); });
modelBuilder.Entity<Rin1>(e => { e.ToTable("RIN1"); e.HasKey(x => new { x.DocEntry, x.LineNum }); });
```
Add `public bool RefundsEnabled { get; set; } = false;` to `AutoPushOptions`. No database migration is needed for refunds: they reuse the existing `FiscalInvoices` columns.

### 13.3 `FiscalisationService` changes
- `SendAsync`: catch `SdcException` and set `Failed` (the SDC answered and refused); a transport or parse error must leave the row `Pending` with `ErrorMessage = "Unconfirmed: ..."`, so recovery checks the SDC before anything is resent. Auto-push retries only `Failed`.
- Refunds: `BuildCancellationRequestAsync`, `SendCancellationAsync` and `SubmitCancellationAsync` are removed and replaced by `SubmitRefundAsync(FiscalInvoice)`, which maps the SAP document through `InvoiceMapper`, looks up the signed original, sets `ReferentDocumentNumber` and sends through the normal `SendAsync`. See 7.4 and `Known_bugs.md` (`KB-01`).
- `RecoverPendingAsync`, `NotFound` branch: set `row.NextAttemptAt = DateTime.UtcNow;` so auto-push resends it.

### 13.4 Worker heartbeat and pause
In `AutoPushWorker` and `InvoiceEmailWorker`, inside the `try`, right after `using var scope = ...` (use `"email"` and `EmailPaused` in the email worker):
```csharp
var rt = scope.ServiceProvider.GetRequiredService<RuntimeSettings>();
await rt.TouchAsync("autopush", ct);
if (await rt.IsTrueAsync(RuntimeSettings.AutoPushPaused, ct)) continue;
```

### 13.5 `Program.cs`
```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;

// Auto-push and email
builder.Services.Configure<AutoPushOptions>(builder.Configuration.GetSection("AutoPush"));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddScoped<AutoPushService>();
builder.Services.AddScoped<InvoiceEmailService>();
builder.Services.AddSingleton<InvoiceEmailRenderer>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<GraphEmailSender>();          // singleton so the Graph token is cached
builder.Services.AddHostedService<AutoPushWorker>();
builder.Services.AddHostedService<InvoiceEmailWorker>();
// PendingRecoveryWorker stays registered as it is

// Admin: LDAP sign-in + JWT
builder.Services.Configure<LdapOptions>(builder.Configuration.GetSection("Ldap"));
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
builder.Services.AddSingleton<LdapAuthService>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddScoped<RuntimeSettings>();
builder.Services.AddScoped<AdminService>();

var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
if (jwt.Key.Length < 32)
    throw new InvalidOperationException("Jwt:Key must be at least 32 characters (user-secrets or environment variable).");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = jwt.Issuer,
            ValidateAudience = true, ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
            ValidateLifetime = true, ClockSkew = TimeSpan.FromMinutes(1), NameClaimType = "name"
        };
    });
builder.Services.AddAuthorization();
var origins = builder.Configuration.GetSection("Admin:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(o => o.AddPolicy("Admin", p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));
```
Pipeline, before `app.MapControllers()`, in this order:
```csharp
app.Use(async (ctx, next) =>      // lets an allowed browser origin call a private IP (Chrome private-network check)
{
    if (ctx.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
        ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    await next();
});
app.UseCors("Admin");
app.UseAuthentication();
app.UseAuthorization();
```
`/api/fiscal/*` keeps using `ApiKeyFilter` and has no `[Authorize]`; `/api/admin/*` uses JWT only.

---

## 14. Production deployment (Linux)

**Kestrel** listens on localhost only, **nginx** terminates HTTPS, **systemd** runs and restarts the app. Callers use HTTPS only; never expose port 5000 or accept plain HTTP (the API key travels in a header).

### 14.1 Publish
```bash
dotnet publish -c Release -o /opt/ers-fiscal
sudo useradd --system --no-create-home --shell /usr/sbin/nologin ersfiscal
sudo chown -R ersfiscal:ersfiscal /opt/ers-fiscal
```

### 14.2 One key per caller
```bash
openssl rand -hex 32     # once for EMA, once per Macmobile caller
```
Hex keys contain no special characters, so neither a shell nor the env file can mangle them. Hand each key to its owner privately (in person or a password manager), never by email or chat.

### 14.3 Secrets file
`/etc/ers-fiscal/ers-fiscal.env`, owned by root, mode 600 (systemd reads it as root before dropping privileges):

```bash
sudo mkdir -p /etc/ers-fiscal && sudo nano /etc/ers-fiscal/ers-fiscal.env
sudo chown root:root /etc/ers-fiscal/ers-fiscal.env && sudo chmod 600 /etc/ers-fiscal/ers-fiscal.env
```
```ini
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:5000

Sdc__BaseUrl=<production SDC URL ending in /api/>
Sdc__Pin=<sdc pin>

ApiKeys__0__Name=EMA
ApiKeys__0__Key=<hex key 1>
ApiKeys__0__SourceSystem=EMA
ApiKeys__1__Name=Macmobile-A
ApiKeys__1__Key=<hex key 2>
ApiKeys__1__SourceSystem=MACMOBILE

ConnectionStrings__<FiscalDb>=Host=localhost;Database=<db>;Username=<user>;Password=<password>
ConnectionStrings__<SapDb>=<read-only sap connection string>

Recovery__IntervalSeconds=60
Recovery__MinAgeSeconds=120

AutoPush__Enabled=false
AutoPush__StartFromDate=<go-live date, yyyy-MM-dd>
Email__Enabled=false
Email__TenantId=<tenant>
Email__ClientId=<client id>
Email__ClientSecret=<secret>
Email__SenderEmail=<invoices mailbox>
Email__RedirectAllTo=<your own address while testing>

Ldap__Host=<dc host>
Ldap__UpnSuffix=<domain>
Ldap__SearchBase=<DC=...,DC=...>
Ldap__RequiredGroupDn=<CN=ERS-Admins,OU=...,DC=...>
Jwt__Key=<32+ random characters>
Admin__AllowedOrigins__0=<https origin of the admin UI>
```
`TaxLabels` can stay in `appsettings.Production.json` (no secrets) or be set as `TaxLabels__S1=<label>`.

### 14.4 systemd
`/etc/systemd/system/ers-fiscal.service`:
```ini
[Unit]
Description=ERS Fiscalisation API
After=network.target postgresql.service

[Service]
WorkingDirectory=/opt/ers-fiscal
ExecStart=/usr/bin/dotnet /opt/ers-fiscal/ERS_Intergration.dll
EnvironmentFile=/etc/ers-fiscal/ers-fiscal.env
User=ersfiscal
Restart=always
RestartSec=5
KillSignal=SIGINT
TimeoutStopSec=30
SyslogIdentifier=ers-fiscal

[Install]
WantedBy=multi-user.target
```
```bash
sudo systemctl daemon-reload && sudo systemctl enable --now ers-fiscal
sudo systemctl status ers-fiscal
journalctl -u ers-fiscal -f        # live logs
```

### 14.5 nginx
```nginx
server { listen 80; server_name fiscal.example.com; return 301 https://$host$request_uri; }
server {
    listen 443 ssl;
    server_name fiscal.example.com;
    ssl_certificate     /etc/ssl/certs/fiscal.crt;      # Let's Encrypt or internal CA
    ssl_certificate_key /etc/ssl/private/fiscal.key;
    client_max_body_size 1m;
    location / {
        proxy_pass http://127.0.0.1:5000;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_read_timeout 90s;
    }
}
```
Keep `proxy_read_timeout` **longer than the app's SDC HttpClient timeout**; otherwise nginx answers 504 instead of the app's 409 Pending and the caller cannot tell the invoice may have been signed. The admin UI can be served as static files from the same nginx (same origin, no CORS).

### 14.6 LDAPS trust, firewall, network
- The Linux server must trust the domain controller's certificate: copy the internal CA `.crt` to `/usr/local/share/ca-certificates/` and run `sudo update-ca-certificates`.
- Open only 443 (and 80 for the redirect). Port 5000 is bound to 127.0.0.1.
- The server must reach the SDC, PostgreSQL, SAP SQL, the domain controller (636) and Microsoft Graph (443).

### 14.7 Smoke test
```bash
curl -i https://fiscal.example.com/api/fiscal/invoices/EMA/0                                   # 401 (no key)
curl -i -H "X-Api-Key: <ema key>" https://fiscal.example.com/api/fiscal/invoices/EMA/0         # 404
curl -i -H "X-Api-Key: <ema key>" https://fiscal.example.com/api/fiscal/invoices/MACMOBILE/0   # 403
curl -k -X POST https://fiscal.example.com/api/admin/auth/login -H "Content-Type: application/json"      -d '{"username":"<ad user>","password":"<password>"}'                                     # 200 + token
curl -k https://fiscal.example.com/api/admin/dashboard -H "Authorization: Bearer <token>"       # 200
```

### 14.8 Adding, revoking and rotating keys
Every change ends with `sudo systemctl restart ers-fiscal`. **Add:** add the next `ApiKeys__N__...` entries. **Revoke:** delete its three lines. **Rotate:** add the new key as an extra entry for the same caller, wait until they have switched, then remove the old one. Restart outside business hours where possible: a request in flight during a restart may end up Pending, which the caller handles by retrying the same call.

---

## 15. Go-live checklist

1. Deploy with `AutoPush:Enabled=false` and `Email:Enabled=false`; apply the schema changes (13.2).
2. Set `AutoPush:StartFromDate` to the go-live date.
3. Create the AD group, set the `Ldap__*` settings and `Jwt__Key`, install the CA, and confirm admin sign-in works (14.7).
4. Enable `AutoPush` only, against the **DevSDC**. Watch invoices go `Queued` to `Pending` to `Signed` in the admin UI.
5. Enable `Email` with `RedirectAllTo` set to your own address. Check the message in Gmail, Outlook and on a phone. Rows sent in test mode are marked `Sent`: before real sending use a fresh `StartFromDate` or resend those rows from the UI.
6. Switch to the production SDC (`Sdc:BaseUrl`, `Sdc:Pin`, `TaxLabels`) and repeat step 4 with one real invoice.
7. Clear `Email:RedirectAllTo` to start emailing customers.
8. Refunds stay off (`AutoPush:RefundsEnabled=false`) in production until acceptance tests 14 to 18 have passed against the sandbox, ERS has confirmed the open points in KB-01, and `InvoiceRefundEmail.html` has been checked in a mail client.
9. Confirm the release conditions in section 20 are met.

---

## 16. Operations runbook

| What you see | Meaning | What to do |
|---|---|---|
| Dashboard: worker `stalled` or `off` | No heartbeat: the sweep is stuck (for example waiting on the SDC), the API is down, or the worker is disabled in settings | `journalctl -u ers-fiscal -f`; restart if needed; check `Enabled` |
| Invoices stay `Queued` | Worker paused, stalled, or SDC down (a sweep stops after `MaxConsecutiveFailures`) | Check the worker state and SDC reachability; they resume automatically |
| `Pending` | Outcome unknown. May already be signed | **Never resend.** Wait for recovery, or use Re-check. If still Pending after a long time, check the SDC/ERS portal manually |
| `Failed` | SDC refused it or never received it | Retries automatically with backoff. Read `ErrorMessage` |
| `NeedsReview`, `MAPPING` | Bad SAP data (e.g. missing tax label) | Fix in SAP, then Retry |
| `NeedsReview`, `SDC_REJECTED` | The SDC refused it repeatedly | Read the error, correct the cause, Retry |
| `NeedsReview` with an unreadable SDC response | The SDC has a record; it may be signed | Check manually. Retry and Skip are disabled on purpose |
| `Skipped`, `NO_BASE_INVOICE` | A credit memo that is not linked to any A/R invoice, so there is nothing to refund in ERS | Nothing to do. If accounting needs a fiscal document for it, create it by hand in the ERS portal |
| `NeedsReview`, refund, "not based on one single A/R invoice" | Credit memo lines come from different invoices, or only some lines from an invoice | Decide with accounting; refund by hand in ERS if needed |
| `NeedsReview`, refund, "cancelled but also has a credit memo" | Refunding both would refund twice | Decide with accounting which refund stands |
| A credit memo has no refund row at all | Its invoice is not `Signed` (yet), the credit memo is older than `CancellationLookbackDays`, or `RefundsEnabled` is false | Check the invoice row; see KB-20 |
| Email `NoAddress` | No address in SAP | Enter an address and send, or wait for MasterData (re-checked every 4 h) |
| Email `GaveUp` | Max attempts reached | Read the error (Graph permissions, mailbox, address), then Resend |
| Email `Skipped` | Invoice was cancelled | Nothing to do |
| Need to stop everything quickly | | Pause both workers in the UI (no restart) |

Restart is safe at any time: queue state lives in the database and sweeps are idempotent.

---

## 17. Acceptance tests for review

Run against the DevSDC and a test mailbox.

| # | Test | Expected |
|---|---|---|
| 1 | Call the push API without a key / with a key for the wrong system | 401 / 403 |
| 2 | Create an EMA invoice in SAP | `Queued`, then `Signed` after `SettleMinutes`; email created |
| 3 | Cancel an invoice in SAP before it is sent | `Skipped` (`CANCELLED_BEFORE_SEND`); nothing sent |
| 4 | Make the SDC unreachable | Failures back off (1, 5, 15, 60, 240 min); the sweep stops after 5 in a row; recovers when the SDC returns |
| 5 | Force an SDC timeout | Row `Pending`; push API returns 409; recovery resolves it |
| 6 | Email with `RedirectAllTo` set | Arrives only at that address, subject prefixed `[TEST for ...]` |
| 7 | Invoice whose customer has no email | Email `NoAddress`, no attempt used. Enter an address in the UI: it is sent |
| 8 | Cancel an invoice in SAP after it was signed but before its email is sent | Email `Skipped`; nothing sent |
| 9 | Pause both workers, then resume | Nothing is processed while paused; state shows `paused`, then `running` |
| 10 | Sign in as an AD user outside the group; as a member; with 5 wrong passwords | Refused; accepted; account locked for 5 minutes |
| 11 | Resend a `Sent` email without and with `confirmSent` | 409 with the previous send details; queued |
| 12 | Retry a `NeedsReview` row caused by a missing tax label after fixing SAP | Back to `Queued`, then `Signed` |
| 13 | Review the audit log after tests 7, 9, 11, 12 | One entry each, with user, time and before-state |
| 14 | With `RefundsEnabled=true`, post a partial credit memo (one line) against a signed invoice | `CM-<DocEntry>` row, `Signed`; the receipt is an `NR` referencing the invoice's SDC number and totals only the credited line |
| 15 | Cancel a signed invoice in SAP | `CXL-<DocEntry>` row, `Signed`, full amount refunded; the original invoice email is not resent |
| 16 | Post a credit memo that is not copied from any invoice | `Skipped`, `NO_BASE_INVOICE`; nothing sent; not counted as a failure |
| 17 | Post a credit memo against an invoice that is not signed yet, then let the invoice sign | No refund row until the invoice is `Signed`; then `CM-` row is queued and sent |
| 18 | Refund email with `RedirectAllTo` set | Arrives only at that address with the `[TEST for ...]` prefix, refund wording, amber accent, original invoice and reason shown |

---

## 18. Security summary

- Two separate authentication schemes: per-caller API keys for the push API, AD sign-in with a short-lived JWT for the admin API. The `*` key is for development only.
- All traffic over HTTPS; Kestrel is bound to localhost; LDAPS is required for AD.
- All secrets live in the root-only environment file or user-secrets, never in git.
- Admin access is restricted to one AD group and every manual action is audited.
- The admin API enforces safety rules on the server (no resend of a possibly-signed invoice, confirmation before re-sending a sent email), not just in the UI.
- The SAP login should be read-only; the service never writes to SAP.
- Recommended for the Graph app registration: restrict `Mail.Send` to the invoices mailbox with an Exchange Online Application Access Policy, because application permissions otherwise apply to every mailbox in the tenant.

---

## 19. Not covered yet

- Debit notes and a dedicated credit-note document type (the SDC rejects `Cancellation`, `DebitNote` and `CreditNote` `invoiceType` values with `2805`; refunds use `Normal` + `Refund`).
- Confirmation from ERS of the refund rules (payment type, `referentDocumentDT`, refund limits, treatment of cancelled invoices): see `Known_bugs.md` (KB-01, KB-18).
- Refunds in the admin UI: retry and skip for refund rows (KB-19), and handling of a credit memo cancelled after its refund was signed (KB-21).
- Rate limiting on the API.
- Confirmed SDC lookup for Pending recovery (see section 6).
- Offline invoicing. ERS likely does not allow invoices without an SDC; this is a business decision.
- The admin UI itself (separate project that consumes the API in section 9), an email preview endpoint, and a per-attempt email history table.

---

## 20. Review and sign-off

Open items, known defects and hardening tasks are tracked in `Known_bugs.md`. **Release conditions:** every item marked *Blocker* in `Known_bugs.md` must be closed, or accepted in writing by the approvers below, before `AutoPush:Enabled` and `Email:RedirectAllTo` are changed for production.

| Role | Name | Decision | Date | Signature |
|---|---|---|---|---|
| Developer | | | | |
| IT manager (technical review) | | | | |
| Finance / fiscal compliance | | | | |