using Daqifi.Desktop.Loggers;
using Daqifi.Desktop.Models;
using Daqifi.Desktop.ViewModels;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>
/// #1034: the default name of a new profile was "DAQiFi Profile" and the date and time. On a phone
/// the row cut it with an ellipsis, and the row already shows the date on the line below. The
/// default is now "Profile N", with the lowest N that no profile has.
/// </summary>
[Collection(ConnectionManagerSingletonCollection.Name)]
public sealed class ProfileDefaultNameTests : IDisposable
{
    private readonly List<Profile> _added = [];
    private readonly ProfilesPaneViewModel _pane;

    public ProfileDefaultNameTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _pane = new ProfilesPaneViewModel { MarshalToUiThread = action => action() };
    }

    public void Dispose()
    {
        _pane.Cleanup();
        foreach (var profile in _added) LoggingManager.Instance.SubscribedProfiles.Remove(profile);
    }

    [Fact]
    public void A_new_profile_is_named_with_the_lowest_free_number()
    {
        var existing = LoggingManager.Instance.SubscribedProfiles.Select(p => p.Name).ToList();
        Assert.DoesNotContain(existing, name => name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase));

        _pane.OpenNewDrawerCommand.Execute(null);
        Assert.Equal("Profile 1", _pane.NewProfileName);

        Add("Profile 1");
        Add(" profile 2 ");
        Add("Profile 4");

        _pane.OpenNewDrawerCommand.Execute(null);
        Assert.Equal("Profile 3", _pane.NewProfileName);
    }

    [Fact]
    public void The_default_name_has_no_date()
    {
        _pane.OpenNewDrawerCommand.Execute(null);

        Assert.DoesNotContain("/", _pane.NewProfileName, StringComparison.Ordinal);
        Assert.DoesNotContain(":", _pane.NewProfileName, StringComparison.Ordinal);
        Assert.True(_pane.NewProfileName.Length <= "Profile 999".Length, _pane.NewProfileName);
    }

    private void Add(string name)
    {
        var profile = new Profile { Name = name, ProfileId = Guid.NewGuid(), CreatedOn = DateTime.Now, Devices = [] };
        LoggingManager.Instance.SubscribedProfiles.Add(profile);
        _added.Add(profile);
    }
}
