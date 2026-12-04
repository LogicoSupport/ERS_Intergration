using ERS_Intergration.Models;
using Microsoft.Extensions.Options;

namespace ERS_Intergration.Services
{
    /// <summary>Runs separately from the fiscal worker so a slow or broken mail server can never delay fiscalisation.</summary>
    public class InvoiceEmailWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<InvoiceEmailWorker> _log;
        private readonly EmailOptions _email;
        private readonly AutoPushOptions _autoPush;

        public InvoiceEmailWorker(IServiceScopeFactory scopes, ILogger<InvoiceEmailWorker> log,
                                  IOptions<EmailOptions> email, IOptions<AutoPushOptions> autoPush)
        {
            _scopes = scopes; _log = log; _email = email.Value; _autoPush = autoPush.Value;
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            if (!_email.Enabled)
            {
                _log.LogInformation("Invoice emails are disabled (Email:Enabled = false).");
                return;
            }
            if (_autoPush.StartFromDate is null)
            {
                _log.LogCritical("AutoPush:StartFromDate is not set. Invoice emails will NOT run, so old invoices are never emailed by accident.");
                return;
            }
            if (!string.IsNullOrWhiteSpace(_email.RedirectAllTo))
                _log.LogWarning("Email TEST MODE: all invoice emails are redirected to {Address}", _email.RedirectAllTo);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, _email.IntervalSeconds)));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var svc = scope.ServiceProvider.GetRequiredService<InvoiceEmailService>();
                        var queued = await svc.EnqueueSignedAsync(ct);
                        var (sent, failed) = await svc.SendDueAsync(ct);
                        if (queued + sent + failed > 0)
                            _log.LogInformation("Invoice emails: queued {Queued}, sent {Sent}, failed {Failed}", queued, sent, failed);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        _log.LogError(ex, "Invoice email sweep failed");
                    }
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
        }
    }
}
