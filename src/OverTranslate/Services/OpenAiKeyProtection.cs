using System.Security.Cryptography;
using System.Text;
using OverTranslate.Services.Providers;
using OverTranslate.Translation.OpenAi;

namespace OverTranslate.Services;

internal static class OpenAiKeyProtection
{
    internal static string Binding(string id, string address)
    {
        var url = string.IsNullOrWhiteSpace(address) ? OpenAiCompatibleProvider.DefaultBaseUrl : address.Trim();
        return id + "\n" + (OpenAiChatEndpoint.Resolve(url)?.AbsoluteUri ?? url);
    }

    internal static string Protect(string key, string binding) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes(binding), DataProtectionScope.CurrentUser));

    internal static bool TryRead(string data, string binding, out string key)
    {
        try
        {
            key = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(data),
                Encoding.UTF8.GetBytes(binding), DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            key = "";
            return false;
        }
    }
}
