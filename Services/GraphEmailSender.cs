using Azure.Core;
using Azure.Identity;
using ERS_Intergration.Models;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ERS_Intergration.Services
{
    /// <summary>
    /// Sends through Microsoft Graph (POST /users/{sender}/sendMail) with an app-only token, same approach as bot_manager.
    /// Register as a SINGLETON: the ClientSecretCredential caches its token, so we do not request a new one per email.
    /// </summary>
    public class GraphEmailSender
    {
        private static readonly string[] Scopes = { "https://graph.microsoft.com/.default" };
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly IHttpClientFactory _http;
        private readonly EmailOptions _o;
        private readonly ILogger<GraphEmailSender> _log;
        private readonly Lazy<ClientSecretCredential> _credential;

        public GraphEmailSender(IHttpClientFactory http, IOptions<EmailOptions> opt, ILogger<GraphEmailSender> log)
        {
            _http = http; _o = opt.Value; _log = log;
            _credential = new Lazy<ClientSecretCredential>(() =>
                new ClientSecretCredential(_o.TenantId, _o.ClientId, _o.ClientSecret));
        }

        /// <summary>Returns the Graph request-id (sendMail answers 202 with no body, so there is no message id).</summary>
        public async Task<string?> SendAsync(IEnumerable<string> to, RenderedEmail mail, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_o.TenantId) || string.IsNullOrWhiteSpace(_o.ClientId)
                || string.IsNullOrWhiteSpace(_o.ClientSecret) || string.IsNullOrWhiteSpace(_o.SenderEmail))
                throw new InvalidOperationException("Email:TenantId, ClientId, ClientSecret and SenderEmail must be configured.");

            var token = await _credential.Value.GetTokenAsync(new TokenRequestContext(Scopes), ct);

            var message = new Dictionary<string, object?>
            {
                ["subject"] = mail.Subject,
                ["body"] = new { contentType = "HTML", content = mail.Html },
                ["toRecipients"] = to.Select(a => new { emailAddress = new { address = a } }).ToArray()
            };

            if (!string.IsNullOrWhiteSpace(_o.BccAddress))
                message["bccRecipients"] = new[] { new { emailAddress = new { address = _o.BccAddress.Trim() } } };

            if (mail.QrPng is { Length: > 0 })
            {
                // Inline attachment referenced in the HTML as <img src="cid:fiscal-qr">
                message["attachments"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["@odata.type"] = "#microsoft.graph.fileAttachment",
                        ["name"] = "fiscal-qr.png",
                        ["contentType"] = "image/png",
                        ["contentBytes"] = Convert.ToBase64String(mail.QrPng),
                        ["isInline"] = true,
                        ["contentId"] = "fiscal-qr"
                    }
                };
            }

            var payload = new { message, saveToSentItems = _o.SaveToSentItems };

            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(_o.SenderEmail)}/sendMail")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

            using var res = await _http.CreateClient().SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                _log.LogWarning("Graph sendMail failed: {Status} {Body}", (int)res.StatusCode, body);
                var shortBody = body.Length > 300 ? body[..300] : body;
                throw new InvalidOperationException($"Graph sendMail failed ({(int)res.StatusCode}): {shortBody}");
            }

            return res.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
        }
    }
}
