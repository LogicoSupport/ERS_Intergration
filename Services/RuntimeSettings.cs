using ERS_Intergration.DataContext;
using ERS_Intergration.Models;
using Microsoft.EntityFrameworkCore;

namespace ERS_Intergration.Services
{
    /// <summary>Pause switches and worker heartbeats, stored in the AppSetting table so no restart is needed.</summary>
    public class RuntimeSettings
    {
        public const string AutoPushPaused = "autopush:paused";
        public const string EmailPaused = "email:paused";
        public static string Heartbeat(string worker) => $"heartbeat:{worker}";

        private readonly FiscalDbContext _db;
        public RuntimeSettings(FiscalDbContext db) { _db = db; }

        public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
            _db.AppSetting.AsNoTracking().Where(x => x.Key == key).Select(x => (string?)x.Value).FirstOrDefaultAsync(ct);

        public async Task<bool> IsTrueAsync(string key, CancellationToken ct = default) =>
            string.Equals(await GetAsync(key, ct), "true", StringComparison.OrdinalIgnoreCase);

        public Task<Dictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            _db.AppSetting.AsNoTracking().ToDictionaryAsync(x => x.Key, x => x.Value, ct);

        public async Task SetAsync(string key, string value, CancellationToken ct = default)
        {
            var now = DateTime.UtcNow;
            var n = await _db.AppSetting.Where(x => x.Key == key)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, value).SetProperty(x => x.UpdatedAt, now), ct);
            if (n > 0) return;

            _db.AppSetting.Add(new AppSetting { Key = key, Value = value, UpdatedAt = now });
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }   // someone inserted it first; fine
        }

        public Task TouchAsync(string worker, CancellationToken ct = default) =>
            SetAsync(Heartbeat(worker), DateTime.UtcNow.ToString("o"), ct);
    }
}
