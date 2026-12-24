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
