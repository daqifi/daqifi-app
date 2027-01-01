using Daqifi.Desktop.Logger;
using Daqifi.Desktop.Services;
using Daqifi.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Daqifi.Avalonia.Tests.ViewModels;

/// <summary>The desktop tells that a recording does not get into the database, until it does.</summary>
[Collection(AppHostCollection.Name)]
public sealed class SavingFaultNoticeTests : IDisposable
{
    private readonly MessageBoxes _messages = new();
    private readonly DaqifiViewModel _shell;

    public SavingFaultNoticeTests()
    {
        Daqifi.Desktop.App.InitializeMobile();
        _shell = new DaqifiViewModel(new NullDialogService()) { MessageBox = _messages };
    }

    public void Dispose() => _shell.Dispose();

    [Fact]
    public void A_fault_gives_a_message_box_and_a_notice_that_goes_when_the_samples_are_saved()
    {
        var since = new DateTime(2027, 1, 1, 23, 15, 0);

        _shell.ShowSavingFault(new SavingFault(since, new SqliteException("SQLite Error 5: 'database is locked'.", 5)));

        var (title, text) = Assert.Single(_messages.Shown);
        Assert.Equal("Recording Is Not Being Saved", title);
        Assert.StartsWith(
            $"Nothing has been saved since {since:T}. The app could not write to its database on this computer. (SQLite Error 5: 'database is locked'.)",
            text, StringComparison.Ordinal);
        Assert.Equal(text, Assert.Single(_shell.NotificationList).Message);

        _shell.ShowSavingFault(null);
        Assert.Empty(_shell.NotificationList);
        Assert.Single(_messages.Shown);
    }

    [Theory]
    [InlineData(false, "The disk on this computer is full.")]
    [InlineData(true, "The storage of this phone is full.")]
    public void A_full_disk_is_named(bool onPhone, string expected) =>
        Assert.Contains(expected, SavingFaultText.Describe(new SavingFault(DateTime.Now, new SqliteException("full", 13)), onPhone), StringComparison.Ordinal);

    /// <summary>Records each message box instead of a window.</summary>
    private sealed class MessageBoxes : IMessageBoxService
    {
        internal List<(string Title, string Text)> Shown { get; } = [];

        public Task<MessageBoxResult> ShowAsync(
            string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            Shown.Add((caption, messageBoxText));
            return Task.FromResult(MessageBoxResult.OK);
        }

        /// <summary>The label of the second button of the last box that had one.</summary>
        internal string? Action { get; private set; }

        /// <summary>Whether the user picks that button.</summary>
        internal bool PickAction { get; set; }

        public async Task<MessageBoxResult> ShowWithActionAsync(
            string messageBoxText, string caption, string actionLabel, MessageBoxImage icon)
        {
            Action = actionLabel;
            await ShowAsync(messageBoxText, caption, MessageBoxButton.OK, icon);
            return PickAction ? MessageBoxResult.Yes : MessageBoxResult.OK;
        }
    }
}
