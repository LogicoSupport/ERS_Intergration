using System.Net.Mail;

namespace ERS_Intergration.Services
{
    public static class EmailAddressParser
    {
        private static readonly char[] Seps = { ';', ',', ' ', '\r', '\n' };

        public static List<string> Parse(string? raw)
        {
            var list = new List<string>();
            foreach (var p in (raw ?? "").Split(Seps, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (MailAddress.TryCreate(p, out var ma)) list.Add(ma.Address);
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
