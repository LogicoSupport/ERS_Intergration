namespace ERS_Intergration.Services
{
    public class AutoPushWorker : BackgroundService
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<AutoPushWorker> _log;
        private readonly TimeSpan _interval;
        private readonly bool _enabled;

        public AutoPushWorker(IServiceScopeFactory scopes, ILogger<AutoPushWorker> log, IConfiguration cfg)
        {
            _scopes = scopes;
            _log = log;
            _enabled = cfg.GetValue("AutoPush:Enabled", true);
            _interval = TimeSpan.FromSeconds(cfg.GetValue("AutoPush:IntervalSeconds", 60));
        }

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            if (!_enabled)
            {
                _log.LogInformation("Auto-push is disabled");
                return;
            }

            using var timer = new PeriodicTimer(_interval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try
                    {
                        using var scope = _scopes.CreateScope();
                        var autoPush = scope.ServiceProvider.GetRequiredService<AutoPushService>();
                        await autoPush.RunOnceAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _log.LogError(ex, "Auto-push sweep failed");
                    }
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
        }
    }
}
