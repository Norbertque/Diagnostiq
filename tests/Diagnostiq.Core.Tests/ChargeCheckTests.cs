using Diagnostiq.Core.Hardware;

namespace Diagnostiq.Core.Tests;

public class ChargeCheckTests
{
    private static BatteryLive Reading(int percent = 60, bool? charging = false, int? rateMw = 0, long? remaining = 30_000, bool? onAc = true) =>
        new(percent, onAc, charging, 0, rateMw, remaining);

    /// <summary>Feeds readings until the check is done (or they run out) and returns the verdict and how many were used.</summary>
    private static (ChargeVerdict Verdict, int Used) Feed(params BatteryLive?[] readings)
    {
        var check = new ChargeCheck();
        int used = 0;
        foreach (var r in readings)
        {
            used++;
            if (check.Add(r)) break;
        }
        return (check.Verdict, used);
    }

    [Fact]
    public void Rate_is_read_once_it_settles_not_right_after_plug_in()
    {
        // The usual pattern: charging at once, but the rate starts at a few hundred milliwatts and climbs.
        var (v, used) = Feed(Reading(charging: true, rateMw: 300), Reading(charging: true, rateMw: 12_000),
            Reading(charging: true, rateMw: 41_000), Reading(charging: true, rateMw: 44_500), Reading(charging: true, rateMw: 45_000));
        Assert.Equal(ChargeState.Charging, v.State);
        Assert.Equal(44.5, v.Watts);
        Assert.Equal("charging at 45 W", v.Detail);
        Assert.Equal(4, used);
    }

    [Fact]
    public void A_rate_that_never_becomes_meaningful_is_left_out_instead_of_0_W()
    {
        var (v, used) = Feed(Enumerable.Repeat<BatteryLive?>(Reading(charging: true, rateMw: 400), ChargeCheck.MaxReadings).ToArray());
        Assert.Equal(ChargeState.Charging, v.State);
        Assert.Null(v.Watts);
        Assert.Equal("charging", v.Detail);
        Assert.Equal(1 + ChargeCheck.RateReadings, used);
    }

    [Fact]
    public void Nearly_full_battery_gets_time_to_start_charging()
    {
        // At 99 % the controller starts a few seconds after plug-in: that's charging, not "already full".
        var v = Feed(Reading(99), Reading(99), Reading(99), Reading(99, charging: true, rateMw: 8_000), Reading(99, charging: true, rateMw: 8_200)).Verdict;
        Assert.Equal(ChargeState.Charging, v.State);
        Assert.Equal("charging at 8 W", v.Detail);
    }

    [Fact]
    public void Charging_without_the_flag_is_still_charging()
    {
        // Some firmware never sets the charging flag; a charge rate or rising stored energy shows it.
        Assert.Equal(ChargeState.Charging, Feed(Reading(charging: null, rateMw: 30_000), Reading(charging: null, rateMw: 30_000)).Verdict.State);
        Assert.Equal(ChargeState.Charging, Feed(Reading(charging: false, rateMw: null, remaining: 30_000),
            Reading(charging: false, rateMw: null, remaining: 30_060), Reading(charging: false, rateMw: null, remaining: 30_120)).Verdict.State);
    }

    [Fact]
    public void Gauge_jitter_is_not_charging()
    {
        // A single small step up in stored energy, then back: noise, not a charging battery.
        long[] remaining = [30_000, 30_010, 30_030, 30_000, 30_025, 30_000, 30_000, 30_000, 30_000, 30_000, 30_000, 30_000];
        var v = Feed(remaining.Select(r => (BatteryLive?)Reading(charging: false, rateMw: null, remaining: r)).ToArray()).Verdict;
        Assert.Equal(ChargeState.NotCharging, v.State);
    }

    [Fact]
    public void A_rate_still_climbing_when_time_runs_out_is_left_out()
    {
        // Doubling every second never settles: reporting the last figure would understate the charger.
        var (v, used) = Feed([.. new[] { 1_000, 2_000, 4_000, 8_000, 16_000, 32_000, 64_000, 90_000 }.Select(r => (BatteryLive?)Reading(charging: true, rateMw: r))]);
        Assert.Equal(1 + ChargeCheck.RateReadings, used);
        Assert.Null(v.Watts);
        Assert.Equal("charging", v.Detail);
    }

    [Fact]
    public void A_missed_reading_restarts_the_settling()
    {
        var (v, used) = Feed(Reading(charging: true, rateMw: 40_000), null, Reading(charging: true, rateMw: 41_000), Reading(charging: true, rateMw: 41_500));
        Assert.Equal(4, used);
        Assert.Equal(41.5, v.Watts);
    }

    [Fact]
    public void Not_charging_waits_the_full_time()
    {
        var (v, used) = Feed(Enumerable.Repeat<BatteryLive?>(Reading(62), 20).ToArray());
        Assert.Equal(ChargeState.NotCharging, v.State);
        Assert.Equal(ChargeCheck.MaxReadings, used);
        Assert.Equal("Windows reports it plugged in but not charging (battery at 62%)", v.Detail);
    }

    [Theory]
    [InlineData(100, "battery already full, so charging couldn't be confirmed")]
    [InlineData(97, "battery at 97%: laptops don't top up a nearly full battery, so charging couldn't be confirmed")]
    public void A_full_battery_that_doesnt_charge_is_not_a_fault(int percent, string detail)
    {
        var v = Feed(Enumerable.Repeat<BatteryLive?>(Reading(percent), ChargeCheck.MaxReadings).ToArray()).Verdict;
        Assert.Equal(ChargeState.NearlyFull, v.State);
        Assert.Equal(detail, v.Detail);
    }

    [Fact]
    public void Unreadable_battery_is_not_charging()
    {
        var (v, used) = Feed(Enumerable.Repeat<BatteryLive?>(null, 20).ToArray());
        Assert.Equal(ChargeState.NotCharging, v.State);
        Assert.Equal(ChargeCheck.MaxReadings, used);
        Assert.Equal("Windows reports it plugged in but not charging", v.Detail);
    }

    [Fact]
    public void On_battery_a_stray_rate_is_not_charging() =>
        Assert.Equal(ChargeState.NotCharging,
            Feed(Enumerable.Repeat<BatteryLive?>(Reading(charging: false, rateMw: 5_000, onAc: false), 20).ToArray()).Verdict.State);

    [Theory]
    [InlineData(0, null)]
    [InlineData(400, null)]
    [InlineData(999, null)]
    [InlineData(1000, 1.0)]
    [InlineData(45_000, 45.0)]
    public void Charge_watts_hides_meaningless_rates(int rateMw, double? watts) =>
        Assert.Equal(watts, Reading(charging: true, rateMw: rateMw).ChargeWatts);
}
