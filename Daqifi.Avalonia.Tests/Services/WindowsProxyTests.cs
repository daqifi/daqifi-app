using System.Net;
using Daqifi.Avalonia.Services;
using Xunit;

namespace Daqifi.Avalonia.Tests.Services;

public sealed class WindowsProxyTests
{
    private readonly WebProxy _proxy = new("http://proxy.example:8080");

    [Fact]
    public void The_proxy_of_the_Windows_settings_gets_the_sign_in()
    {
        Answer(variable: null);

        Assert.Same(CredentialCache.DefaultCredentials, _proxy.Credentials);
    }

    /// <summary>.NET prefers such a proxy to the one of the Windows settings, and it can be anybody's.</summary>
    [Theory]
    [InlineData("HTTP_PROXY")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("ALL_PROXY")]
    [InlineData("https_proxy")]
    public void A_proxy_of_an_environment_variable_gets_no_sign_in(string variable)
    {
        Answer(variable);

        Assert.Null(_proxy.Credentials);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("HTTPS_PROXY")]
    public void A_name_and_password_that_the_proxy_already_has_stay(string? variable)
    {
        var own = new NetworkCredential("name", "password");
        _proxy.Credentials = own;

        Answer(variable);

        Assert.Same(own, _proxy.Credentials);
    }

    private void Answer(string? variable) =>
        WindowsProxy.AnswerWithTheSignIn(() => _proxy, name => name == variable ? "http://other.example:8080" : null);
}
