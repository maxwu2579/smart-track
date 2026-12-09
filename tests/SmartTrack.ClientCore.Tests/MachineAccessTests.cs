using SmartTrack.ClientCore.Machine;
using Xunit;

namespace SmartTrack.ClientCore.Tests;

/// <summary>The HMI-like password levels of the Machine page.</summary>
public sealed class MachineAccessTests : IDisposable
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"machine-access-{Guid.NewGuid():N}");
    private readonly ManualTime _time = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Levels_are_named_as_on_the_HMI()
    {
        Assert.Equal("SUPERVISOR", MachineLevels.Name(3));
        Assert.Equal(7, MachineLevels.Parse("sysadmin"));
        Assert.Equal(5, MachineLevels.Parse("5"));
        Assert.Equal(0, MachineLevels.Parse(""));
        Assert.Null(MachineLevels.Parse("8"));
        Assert.Null(MachineLevels.Parse("BOSS"));
    }

    // The Owner's fixed SYSADMIN password.
    private const string Fixed = "1597";

    [Fact]
    public void Only_a_hash_of_each_password_is_saved_and_the_highest_matching_level_wins()
    {
        var store = new MachinePasswordStore(_directory);
        Assert.Null(store.Set(3, "1111"));
        Assert.Null(store.Set(5, "5555"));

        Assert.DoesNotContain("1111", File.ReadAllText(store.FilePath));
        Assert.DoesNotContain("5555", File.ReadAllText(store.FilePath));
        // SYSADMIN always has its fixed password.
        Assert.Equal([3, 5, 7], new MachinePasswordStore(_directory).Levels());
        Assert.Equal(3, store.Match("1111"));
        Assert.Equal(5, store.Match("5555"));
        Assert.Equal(7, store.Match(Fixed));
        Assert.Null(store.Match("2222"));
        Assert.Null(store.Match(""));
    }

    [Fact]
    public void Levels_6_and_7_cannot_be_given_a_password_and_SYSADMINs_cannot_be_reused()
    {
        var store = new MachinePasswordStore(_directory);
        Assert.Contains("fixed", store.Set(7, "7777"));
        Assert.Contains("fixed", store.Set(6, "6666"));
        Assert.Contains("already", store.Set(3, Fixed));
        Assert.Equal([7], store.Levels());
    }

    [Fact]
    public void Each_level_needs_its_own_valid_password()
    {
        var store = new MachinePasswordStore(_directory);
        Assert.Null(store.Set(3, "1111"));

        Assert.NotNull(store.Set(5, "1111"));
        Assert.NotNull(store.Set(5, "12"));
        Assert.NotNull(store.Set(5, " 1234"));
        Assert.NotNull(store.Set(0, "1234"));
        Assert.NotNull(store.Set(8, "1234"));
        Assert.Null(store.Set(3, null));
        Assert.Equal([7], store.Levels());
    }

    [Fact]
    public void A_password_unlocks_its_level_and_those_below_until_locked_or_idle()
    {
        var store = new MachinePasswordStore(_directory);
        store.Set(3, "1111");
        var access = new MachineAccess(store, _time);
        var changes = 0;
        access.Changed += (_, _) => changes++;

        Assert.Equal(0, access.Level);
        Assert.True(access.Allows(0));
        Assert.False(access.Allows(1));
        Assert.Equal(3, access.Unlock("1111").Level);
        Assert.True(access.Allows(1));
        Assert.True(access.Allows(3));
        Assert.False(access.Allows(5));

        _time.Now += TimeSpan.FromMinutes(20);
        access.Touch();
        _time.Now += TimeSpan.FromMinutes(20);
        Assert.Equal(3, access.Level);
        _time.Now += MachineAccess.IdleLimit;
        Assert.Equal(0, access.Level);

        access.Unlock("1111");
        access.Lock();
        Assert.Equal(0, access.Level);
        Assert.Equal(4, changes);
    }

    [Fact]
    public void Five_wrong_passwords_make_the_next_try_wait()
    {
        var store = new MachinePasswordStore(_directory);
        store.Set(3, "1111");
        var access = new MachineAccess(store, _time);
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(access.Unlock("0000").Level);
        }

        Assert.Null(access.Unlock("1111").Level);
        _time.Now += TimeSpan.FromSeconds(31);
        Assert.Equal(3, access.Unlock("1111").Level);
    }

    [Fact]
    public void The_settings_need_the_fixed_SYSADMIN_password()
    {
        var store = new MachinePasswordStore(_directory);
        var access = new MachineAccess(store, _time);
        store.Set(3, "1111");
        Assert.False(access.AllowsSettings);
        access.Unlock("1111");
        Assert.False(access.AllowsSettings);
        access.Unlock(Fixed);
        Assert.True(access.AllowsSettings);
    }

    [Fact]
    public void A_password_is_changed_by_its_level_or_a_higher_one()
    {
        var store = new MachinePasswordStore(_directory);
        var access = new MachineAccess(store, _time);
        store.Set(3, "3333");
        Assert.False(access.AllowsPasswordChange(1));
        access.Unlock("3333");
        Assert.True(access.AllowsPasswordChange(1));
        Assert.True(access.AllowsPasswordChange(3));
        Assert.False(access.AllowsPasswordChange(5));
        access.Unlock(Fixed);
        Assert.True(access.AllowsPasswordChange(5));
    }

    [Fact]
    public void The_FUKA_rows_need_the_HMI_levels()
    {
        int Level(string address) => BuiltInProfiles.Fuka.Items.Where(item => item.Address == address && item.Writes).Select(item => item.Level).Distinct().Single();

        Assert.Equal(0, Level("M410"));
        Assert.Equal(0, Level("D130"));
        Assert.Equal(1, Level("D262"));
        Assert.Equal(3, Level("D134"));
        Assert.Equal(3, Level("D251"));
        Assert.Equal(5, Level("D140"));
        Assert.Equal(5, Level("D200"));
        Assert.Equal(7, Level("D150"));
        Assert.Equal(7, Level("D400"));
        Assert.All(BuiltInProfiles.Fuka.Items.Where(item => !item.Writes), item => Assert.Equal(0, item.Level));
        Assert.Empty(BuiltInProfiles.Fuka.Problems());
    }
}
