using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Novell.Directory.Ldap;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;

namespace ERS_Intergration.Services
{
    public class LdapOptions
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 636;
        /// <summary>Keep true (LDAPS). With false the password travels in clear text.</summary>
        public bool UseSsl { get; set; } = true;
        /// <summary>Appended to the username for the bind (user@UpnSuffix), e.g. yourdomain.local</summary>
        public string UpnSuffix { get; set; } = "";
        /// <summary>Where to look for the user, e.g. DC=yourdomain,DC=local</summary>
        public string SearchBase { get; set; } = "";
        /// <summary>Only members of this group (nested groups count) may sign in. Required: empty = nobody gets in.</summary>
        public string RequiredGroupDn { get; set; } = "";
        /// <summary>Temporary escape hatch if the Linux box does not trust your internal CA yet. Prefer installing the CA.</summary>
        public bool SkipCertificateValidation { get; set; }
    }

    public class JwtOptions
    {
        public string Key { get; set; } = "";          // at least 32 characters, keep in user-secrets / env var
        public string Issuer { get; set; } = "ERS_Intergration";
        public string Audience { get; set; } = "ers-admin-ui";
        public int ExpiryMinutes { get; set; } = 480;
    }

    public record LdapResult(bool Ok, string? Username, string? DisplayName, string? Error, bool Unavailable = false);

    public class LdapAuthService
    {
        private static readonly Regex SamRx = new(@"^[A-Za-z0-9._\-]{1,64}$", RegexOptions.Compiled);
        private const string Denied = "Invalid username or password, or you do not have access.";

        private readonly LdapOptions _o;
        private readonly ILogger<LdapAuthService> _log;

        public LdapAuthService(IOptions<LdapOptions> o, ILogger<LdapAuthService> log) { _o = o.Value; _log = log; }

        public Task<LdapResult> ValidateAsync(string username, string password) =>
            Task.Run(() => Validate(username, password));

        private static string? NormaliseUser(string input)
        {
            var s = (input ?? "").Trim();
            var i = s.IndexOf('\\'); if (i >= 0) s = s[(i + 1)..];     // DOMAIN\user
            i = s.IndexOf('@'); if (i >= 0) s = s[..i];                // user@domain
            return SamRx.IsMatch(s) ? s : null;
        }

        private static string Escape(string s) =>
            s.Replace("\\", "\\5c").Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29").Replace("\0", "\\00");

        private static string? SafeAttr(LdapEntry e, string name)
        {
            try { return e.GetAttribute(name)?.StringValue; } catch (Exception) { return null; }
        }

        private LdapResult Validate(string input, string password)
        {
            var user = NormaliseUser(input);
            // An empty password makes an LDAP simple bind an ANONYMOUS bind that "succeeds": never allow it.
            if (user is null || string.IsNullOrEmpty(password)) return new(false, null, null, Denied);

            if (string.IsNullOrWhiteSpace(_o.Host) || string.IsNullOrWhiteSpace(_o.UpnSuffix)
                || string.IsNullOrWhiteSpace(_o.SearchBase) || string.IsNullOrWhiteSpace(_o.RequiredGroupDn))
            {
                _log.LogError("Ldap settings are incomplete (Host, UpnSuffix, SearchBase and RequiredGroupDn are all required). Admin sign-in is closed.");
                return new(false, null, null, "Sign-in is not configured on the server.", Unavailable: true);
            }

            try
            {
                using var conn = new LdapConnection { SecureSocketLayer = _o.UseSsl };
                if (_o.UseSsl && _o.SkipCertificateValidation)
                    conn.UserDefinedServerCertValidationDelegate += (s, cert, chain, errors) => true;

                conn.Connect(_o.Host, _o.Port);
                conn.Bind($"{user}@{_o.UpnSuffix}", password);

                // 1.2.840.113556.1.4.1941 = AD "in chain" rule, so nested group membership counts
                var filter = $"(&(objectCategory=person)(objectClass=user)(sAMAccountName={Escape(user)})" +
                             $"(memberOf:1.2.840.113556.1.4.1941:={Escape(_o.RequiredGroupDn)}))";

                var results = conn.Search(_o.SearchBase, LdapConnection.ScopeSub, filter,
                                          new[] { "displayName" }, false);
                var found = false;
                string? display = null;
                while (results.HasMore())
                {
                    try
                    {
                        var entry = results.Next();
                        found = true;
                        display ??= SafeAttr(entry, "displayName");
                    }
                    catch (LdapReferralException) { /* AD referrals are not needed here */ }
                }

                if (!found)
                {
                    _log.LogWarning("Admin sign-in: {User} authenticated but is not in the required group", user);
                    return new(false, null, null, Denied);
                }
                return new(true, user, display, null);
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
            {
                _log.LogWarning("Admin sign-in: bad credentials for {User}", user);
                return new(false, null, null, Denied);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Admin sign-in: directory problem");
                return new(false, null, null, "The directory server could not be reached.", Unavailable: true);
            }
        }
    }

    public class TokenService
    {
        private readonly JwtOptions _o;
        public TokenService(IOptions<JwtOptions> o) { _o = o.Value; }

        public (string Token, DateTime ExpiresUtc) Create(string username, string displayName)
        {
            var creds = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_o.Key)), SecurityAlgorithms.HmacSha256);
            var exp = DateTime.UtcNow.AddMinutes(_o.ExpiryMinutes);
            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, username),
                new Claim("name", username),
                new Claim("display", displayName),
                new Claim("role", "admin")
            };
            var jwt = new JwtSecurityToken(_o.Issuer, _o.Audience, claims, DateTime.UtcNow, exp, creds);
            return (new JwtSecurityTokenHandler().WriteToken(jwt), exp);
        }
    }

    /// <summary>5 failed sign-ins for a username = 5 minute lock. Also protects the AD account from being locked out by retries.</summary>
    public static class LoginThrottle
    {
        private static readonly ConcurrentDictionary<string, (int Fails, DateTime LockedUntil)> S = new();

        public static bool IsLocked(string key) => S.TryGetValue(key, out var v) && v.LockedUntil > DateTime.UtcNow;

        public static void Fail(string key) => S.AddOrUpdate(key,
            _ => (1, DateTime.MinValue),
            (_, v) => v.Fails + 1 >= 5 ? (0, DateTime.UtcNow.AddMinutes(5)) : (v.Fails + 1, v.LockedUntil));

        public static void Reset(string key) => S.TryRemove(key, out _);
    }
}
