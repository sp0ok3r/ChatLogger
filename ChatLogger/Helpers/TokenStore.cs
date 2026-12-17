using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ChatLogger.Helpers
{
    // Refresh tokens are encrypted for the current Windows user (DPAPI).
    public static class TokenStore
    {
        private static string PathFor(string user) => Program.SentryFolder + user + "_tkn.data";

        public static bool Exists(string user) => File.Exists(PathFor(user));

        public static void Save(string user, string token)
        {
            Directory.CreateDirectory(Program.SentryFolder);
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(PathFor(user), data);
        }

        public static string Load(string user)
        {
            byte[] data = File.ReadAllBytes(PathFor(user));
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException)
            {
                // Old plain-text token (a JWT): encrypt it now.
                string token = Encoding.UTF8.GetString(data).Trim();
                if (!token.StartsWith("ey")) throw;
                Save(user, token);
                return token;
            }
        }

        public static void Delete(string user) => File.Delete(PathFor(user));
    }
}
