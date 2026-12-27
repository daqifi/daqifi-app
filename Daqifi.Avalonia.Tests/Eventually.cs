using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace Daqifi.Avalonia.Tests;

/// <summary>
/// The suite's one poll loop: waits for a state that the code under test reaches on another thread,
/// and fails with the condition it waited for.
/// </summary>
/// <remarks>
/// It cannot show that something did NOT happen. A test of that kind needs a fixed window, or an
/// event that can only come after the unwanted one.
/// </remarks>
internal static class Eventually
{
    // Only a failing test waits this long, so one limit serves all of them, a loaded CI runner included.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>Waits until <paramref name="condition"/> is true.</summary>
    /// <param name="condition">Read again and again on the pool, so it must be safe to call there.</param>
    /// <param name="because">What went wrong when it stays false.</param>
    /// <param name="saw">Reads the state to report, after the limit.</param>
    /// <param name="expression">Filled in by the compiler.</param>
    public static Task True(
        Func<bool> condition,
        string? because = null,
        Func<object>? saw = null,
        [CallerArgumentExpression(nameof(condition))] string expression = "") =>
        True(() => Task.FromResult(condition()), because, saw, expression);

    /// <inheritdoc cref="True(Func{bool}, string?, Func{object}?, string)"/>
    public static async Task True(
        Func<Task<bool>> condition,
        string? because = null,
        Func<object>? saw = null,
        [CallerArgumentExpression(nameof(condition))] string expression = "")
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > Limit)
            {
                Assert.Fail(
                    $"Waited {Limit.TotalSeconds:0} s for: {expression}" +
                    (because is null ? "" : $"\n{because}") +
                    (saw is null ? "" : $"\nSaw: {saw()}"));
            }

            // An await, not a sleep (#1179). The work under test is often a Task.Run from this pool
            // thread, so it waits in this thread's own queue; on a busy pool, a sleep kept it there.
            await Task.Delay(10);
        }
    }
}
