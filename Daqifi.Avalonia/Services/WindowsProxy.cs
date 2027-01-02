using System.Net;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// The proxy of a company can ask who the user is. A browser answers with the Windows sign-in, .NET answers
/// nothing unless told to, and each update check and firmware download failed with "407". The answer goes out only
/// when the proxy asks by NTLM or Negotiate, which never send the password.
/// </summary>
public static class WindowsProxy
{
    // With one of these, .NET takes the proxy from there and not from the Windows settings.
    private static readonly string[] Overrides = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"];

    /// <summary>Lets the proxy of the Windows settings have the sign-in. Any other proxy, and one that has its own name and password, stays as it is.</summary>
    public static void AnswerWithTheSignIn(Func<IWebProxy> defaultProxy, Func<string, string?> environment)
    {
        if (Overrides.Any(name => !string.IsNullOrEmpty(environment(name)) || !string.IsNullOrEmpty(environment(name.ToLowerInvariant())))) { return; }

        var proxy = defaultProxy();
        proxy.Credentials ??= CredentialCache.DefaultCredentials;
    }
}
