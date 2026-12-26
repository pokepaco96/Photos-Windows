using PhotosWindows.Platform.Windows;

namespace PhotosWindows.Platform.Windows.Tests;

public class SingleInstanceTests
{
    private static string Profile() => Path.Combine(Path.GetTempPath(), "profile-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_second_instance_leaves_and_the_first_one_is_told_to_show_itself()
    {
        var profile = Profile();
        using var first = SingleInstance.TryClaim(profile);
        Assert.NotNull(first);
        using var shown = new SemaphoreSlim(0);
        first.OnAnotherStarted(() => shown.Release());

        Assert.Null(SingleInstance.TryClaim(profile));
        Assert.True(shown.Wait(5000));
        Assert.Null(SingleInstance.TryClaim(profile.ToUpperInvariant() + "\\"));
        Assert.True(shown.Wait(5000));
    }

    [Fact]
    public async Task One_started_while_the_other_is_closing_waits_for_it_and_starts()
    {
        var profile = Profile();
        var closing = SingleInstance.TryClaim(profile);
        Assert.NotNull(closing);
        closing.OnAnotherStarted(() => { });
        closing.Closing();

        var next = Task.Run(() => SingleInstance.TryClaim(profile));
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(500))); // the library of the other one is still open
        closing.Dispose();
        using var started = await next.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(started);
    }

    [Fact]
    public async Task One_started_while_the_other_is_still_starting_leaves_when_it_can_show_itself()
    {
        var profile = Profile();
        using var starting = SingleInstance.TryClaim(profile);
        Assert.NotNull(starting);
        var second = Task.Run(() => SingleInstance.TryClaim(profile));
        await Task.Delay(300);
        using var shown = new SemaphoreSlim(0);
        starting.OnAnotherStarted(() => shown.Release());
        Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await shown.WaitAsync(5000));
    }

    [Fact]
    public void One_that_never_answers_does_not_keep_the_other_waiting_for_ever()
    {
        var profile = Profile();
        using var stuck = SingleInstance.TryClaim(profile);
        Assert.Null(SingleInstance.TryClaim(profile, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void Another_profile_or_a_later_start_is_not_blocked()
    {
        var profile = Profile();
        using (var first = SingleInstance.TryClaim(profile))
        {
            using var other = SingleInstance.TryClaim(Profile());
            Assert.NotNull(first);
            Assert.NotNull(other);
        }

        using var again = SingleInstance.TryClaim(profile);
        Assert.NotNull(again);
    }
}
