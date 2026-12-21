using Daqifi.Avalonia.Views;
using Xunit;

namespace Daqifi.Avalonia.Tests.Views;

/// <summary>
/// The attach and detach contract of the mobile stream view (#763).
/// </summary>
/// <remarks>
/// <para>
/// On Android, Back on the main screen destroys the activity and keeps the process. Avalonia then
/// attaches the SAME <c>MobileShellView</c> to the next activity. Before #763 the view stopped its
/// render timer and disposed its view model on detach, and did nothing on the next attach. The
/// device still streamed through the disposed view model, but no timer polled it: the Live Graph
/// stayed at zero samples and the silent-stream watchdog never ran.
/// </para>
/// <para>
/// The view itself cannot be built here: this project runs no Avalonia application. So the view
/// hands the whole contract to <see cref="ViewAttachmentLifetime{TViewModel}"/> through plain
/// delegates, and these tests drive it with a recording fake.
/// <see cref="A_detach_then_an_attach_binds_a_new_view_model_and_polls_again"/> is the defect.
/// </para>
/// </remarks>
public sealed class ViewAttachmentLifetimeTests
{
    private readonly List<string> _events = [];
    private readonly List<FakeViewModel> _built = [];

    private ViewAttachmentLifetime<FakeViewModel> Create() =>
        new(
            create: () =>
            {
                var viewModel = new FakeViewModel(_built.Count + 1, _events);
                _built.Add(viewModel);
                _events.Add($"create {viewModel.Id}");
                return viewModel;
            },
            bind: viewModel => _events.Add($"bind {viewModel.Id}"),
            startPolling: () => _events.Add("start"),
            stopPolling: () => _events.Add("stop"),
            replaced: (previous, next) => _events.Add($"replaced {previous.Id} by {next.Id}"));

    [Fact]
    public void Construction_binds_one_view_model_and_does_not_poll()
    {
        var lifetime = Create();

        Assert.Equal(["create 1", "bind 1"], _events);
        Assert.Same(_built[0], lifetime.Current);
    }

    [Fact]
    public void The_first_attach_polls_the_view_model_built_at_construction()
    {
        var lifetime = Create();
        _events.Clear();

        lifetime.Attached();

        Assert.Equal(["start"], _events);
        Assert.Single(_built);
        Assert.False(lifetime.Current.IsDisposed);
    }

    /// <summary>
    /// The release half, unchanged by #763: the poller stops BEFORE the dispose, so no tick can poll
    /// a view model that is in the middle of releasing its device.
    /// </summary>
    [Fact]
    public void A_detach_stops_polling_then_disposes_the_view_model()
    {
        var lifetime = Create();
        lifetime.Attached();
        _events.Clear();

        lifetime.Detached();

        Assert.Equal(["stop", "dispose 1"], _events);
        Assert.True(_built[0].IsDisposed);
    }

    /// <summary>
    /// The defect (#763). Back and reopen on Android is a detach followed by an attach of the same
    /// view. The attach must bind a NEW view model that is not disposed, and polling must run again,
    /// because the poll is what feeds the Live Graph and runs the watchdog.
    /// </summary>
    [Fact]
    public void A_detach_then_an_attach_binds_a_new_view_model_and_polls_again()
    {
        var lifetime = Create();
        lifetime.Attached();
        lifetime.Detached();
        _events.Clear();

        lifetime.Attached();

        Assert.Equal(["create 2", "bind 2", "replaced 1 by 2", "start"], _events);
        Assert.Same(_built[1], lifetime.Current);
        Assert.False(lifetime.Current.IsDisposed);
        Assert.True(_built[0].IsDisposed);
    }

    /// <summary>
    /// #1015: the new view model gets the disposed one, after its bind, so it can show what the
    /// detach ended (a recording). The first attach replaces nothing.
    /// </summary>
    [Fact]
    public void Only_an_attach_after_a_detach_reports_the_replaced_view_model()
    {
        var lifetime = Create();
        lifetime.Attached();
        Assert.DoesNotContain(_events, e => e.StartsWith("replaced", StringComparison.Ordinal));
        lifetime.Detached();
        _events.Clear();

        lifetime.Attached();

        Assert.Equal(["create 2", "bind 2", "replaced 1 by 2", "start"], _events);
        Assert.True(_built[0].IsDisposed, "The replaced view model must be the disposed one.");
    }

    /// <summary>Back and reopen can occur many times in one process.</summary>
    [Fact]
    public void Every_cycle_releases_the_old_view_model_and_builds_a_new_one()
    {
        var lifetime = Create();
        for (var cycle = 0; cycle < 3; cycle++)
        {
            lifetime.Attached();
            lifetime.Detached();
        }
        lifetime.Attached();

        Assert.Equal(4, _built.Count);
        Assert.All(_built.Take(3), viewModel => Assert.True(viewModel.IsDisposed));
        Assert.False(lifetime.Current.IsDisposed);
        Assert.Equal("start", _events[^1]);
    }

    [Fact]
    public void A_second_detach_does_not_dispose_again()
    {
        var lifetime = Create();
        lifetime.Attached();
        lifetime.Detached();
        _events.Clear();

        lifetime.Detached();

        Assert.Equal(["stop"], _events);
        Assert.Equal(1, _built[0].DisposeCount);
    }

    /// <summary>
    /// #1282: Android makes the activity again for a configuration change, for example a new display
    /// size. The same view model must go to the next activity, or a running recording stops.
    /// </summary>
    [Fact]
    public void A_detach_that_keeps_the_view_model_polls_it_again_on_the_next_attach()
    {
        var lifetime = Create();
        lifetime.Attached();
        _events.Clear();

        lifetime.Detached(keep: true);
        lifetime.Attached();

        Assert.Equal(["stop", "start"], _events);
        Assert.Same(_built[0], lifetime.Current);
        Assert.False(lifetime.Current.IsDisposed);
    }

    /// <summary>A kept view model is still released when its activity then closes.</summary>
    [Fact]
    public void A_detach_after_a_kept_one_disposes_the_view_model()
    {
        var lifetime = Create();
        lifetime.Attached();
        lifetime.Detached(keep: true);
        lifetime.Attached();
        _events.Clear();

        lifetime.Detached();

        Assert.Equal(["stop", "dispose 1"], _events);
    }

    [Fact]
    public void A_second_attach_without_a_detach_keeps_the_view_model()
    {
        var lifetime = Create();
        lifetime.Attached();
        _events.Clear();

        lifetime.Attached();

        Assert.Equal(["start"], _events);
        Assert.Single(_built);
    }

    private sealed class FakeViewModel(int id, List<string> events) : IDisposable
    {
        public int Id { get; } = id;

        public int DisposeCount { get; private set; }

        public bool IsDisposed => DisposeCount > 0;

        public void Dispose()
        {
            DisposeCount++;
            events.Add($"dispose {Id}");
        }
    }
}
