using ERS_Intergration.Models;
using Microsoft.Extensions.Options;

namespace ERS_Intergration.Services
{
    public class FiscalAutoPushWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<FiscalAutoPushWorker> _log;
        private readonly AutoPushOptions _opt;

        public FiscalAutoPushWorker(IServiceScopeFactory scopes, ILogger<FiscalAutoPushWorker> log, IOptions<AutoPushOptions> opt)
        {
            _scopes = scopes; _log = log; _opt = opt.Value;
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            if (!_opt.Enabled)
            {
                _log.LogInformation("Fiscal auto-push is disabled (AutoPush:Enabled = false).");
                return;
            }
            if (_opt.StartFromDate is null)
            {
                _log.LogCritical("AutoPush:StartFromDate is not set. Auto-push will NOT run, so old invoices can never be fiscalised by accident.");
                return;
            }

            _log.LogInformation("Fiscal auto-push started. Only invoices created on or after {Start:yyyy-MM-dd} are processed.", _opt.StartFromDate.Value);

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, _opt.IntervalSeconds)));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var svc = scope.ServiceProvider.GetRequiredService<AutoPushService>();
                        await svc.RunOnceAsync(ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        _log.LogError(ex, "Auto-push sweep failed");
                    }
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
        }
    }
}
