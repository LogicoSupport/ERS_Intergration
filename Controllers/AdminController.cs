using ERS_Intergration.Models.Dtos;
using ERS_Intergration.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ERS_Intergration.Controllrts
{
    /// <summary>Sign-in for the admin UI: AD (LDAP) credentials in, short-lived JWT out.</summary>
    [ApiController, Route("api/admin/auth")]
    public class AdminAuthController : ControllerBase
    {
        private readonly LdapAuthService _ldap;
        private readonly TokenService _tokens;
        public AdminAuthController(LdapAuthService ldap, TokenService tokens) { _ldap = ldap; _tokens = tokens; }

        [HttpPost("login"), AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginRequest req)
        {
            var key = (req.Username ?? "").Trim().ToLowerInvariant();
            if (key.Length == 0 || key.Length > 100 || string.IsNullOrEmpty(req.Password))
                return BadRequest(new { error = "Username and password are required." });
            if (LoginThrottle.IsLocked(key))
                return StatusCode(429, new { error = "Too many failed attempts. Try again in a few minutes." });

            var r = await _ldap.ValidateAsync(req.Username!, req.Password!);
            if (r.Unavailable) return StatusCode(503, new { error = r.Error });
            if (!r.Ok) { LoginThrottle.Fail(key); return Unauthorized(new { error = r.Error }); }

            LoginThrottle.Reset(key);
            var (token, exp) = _tokens.Create(r.Username!, r.DisplayName ?? r.Username!);
            return Ok(new { token, expiresUtc = exp, user = new { username = r.Username, displayName = r.DisplayName ?? r.Username } });
        }

        [HttpGet("me"), Authorize]
        public IActionResult Me() => Ok(new
        {
            username = User.Identity?.Name,
            displayName = User.FindFirst("display")?.Value ?? User.Identity?.Name
        });
    }

    [ApiController, Route("api/admin"), Authorize]
    public class AdminController : ControllerBase
    {
        private readonly AdminService _svc;
        public AdminController(AdminService svc) { _svc = svc; }

        private string Actor => User.Identity?.Name ?? "unknown";
        private IActionResult Result(OpResult r) => StatusCode(r.Status, r);

        // ---- dashboard + controls
        [HttpGet("dashboard")]
        public async Task<IActionResult> Dashboard(CancellationToken ct) => Ok(await _svc.GetDashboardAsync(ct));

        [HttpPut("controls")]
        public async Task<IActionResult> Controls([FromBody] ControlsRequest r, CancellationToken ct) =>
            Result(await _svc.SetControlsAsync(r, Actor, ct));

        // ---- invoices
        [HttpGet("invoices")]
        public async Task<IActionResult> Invoices([FromQuery] InvoiceFilter f, CancellationToken ct) =>
            Ok(await _svc.ListInvoicesAsync(f, ct));

        [HttpGet("invoices/{id:long}")]
        public async Task<IActionResult> Invoice(long id, CancellationToken ct)
        {
            var d = await _svc.GetInvoiceAsync(id, ct);
            return d is null ? NotFound(new { error = "Invoice not found." }) : Ok(d);
        }

        [HttpPost("invoices/{id:long}/retry")]
        public async Task<IActionResult> Retry(long id, CancellationToken ct) =>
            Result(await _svc.RetryInvoiceAsync(id, Actor, ct));

        [HttpPost("invoices/{id:long}/skip")]
        public async Task<IActionResult> Skip(long id, [FromBody] SkipRequest r, CancellationToken ct) =>
            Result(await _svc.SkipInvoiceAsync(id, r.Reason, Actor, ct));

        [HttpPost("invoices/{id:long}/recheck")]
        public async Task<IActionResult> Recheck(long id, CancellationToken ct) =>
            Result(await _svc.RecheckInvoiceAsync(id, Actor, ct));

        // ---- emails
        [HttpGet("emails")]
        public async Task<IActionResult> Emails([FromQuery] EmailFilter f, CancellationToken ct) =>
            Ok(await _svc.ListEmailsAsync(f, ct));

        [HttpGet("emails/{id:long}")]
        public async Task<IActionResult> Email(long id, CancellationToken ct)
        {
            var d = await _svc.GetEmailAsync(id, ct);
            return d is null ? NotFound(new { error = "Email not found." }) : Ok(d);
        }

        [HttpPost("emails/{id:long}/resend")]
        public async Task<IActionResult> Resend(long id, [FromBody] ResendRequest r, CancellationToken ct) =>
            Result(await _svc.ResendEmailAsync(id, r ?? new ResendRequest(null), Actor, ct));

        [HttpPost("emails/resend-bulk")]
        public async Task<IActionResult> ResendBulk([FromBody] BulkResendRequest r, CancellationToken ct) =>
            Result(await _svc.ResendBulkAsync(r.Ids, Actor, ct));

        // ---- audit
        [HttpGet("audit")]
        public async Task<IActionResult> Audit([FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
            Ok(await _svc.ListAuditAsync(page, pageSize, ct));
    }
}
