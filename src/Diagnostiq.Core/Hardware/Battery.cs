using Diagnostiq.Core.Interop;
using Diagnostiq.Core.Probing;

namespace Diagnostiq.Core.Hardware;

public sealed record BatteryInfo(
    bool Present,
    int BatteryCount,
    int? ChargePercent,
    bool? OnAcPower,
    long? DesignCapacityMWh,
    long? FullChargeCapacityMWh,
    int? CycleCount)
{
    /// <summary>Full-charge capacity as a share of design capacity (wear = 100 − this).</summary>
    public double? HealthPercent =>
        DesignCapacityMWh is > 0 && FullChargeCapacityMWh is > 0
            ? Math.Min(100.0 * FullChargeCapacityMWh.Value / DesignCapacityMWh.Value, 100.0)
            : null;
}

public static class BatteryProbe
{
    public static BatteryInfo Read()
    {
        Native.GetSystemPowerStatus(out var ps);
        bool? onAc = ps.ACLineStatus switch { 0 => false, 1 => true, _ => null };

        var batteries = Wmi.Query("SELECT EstimatedChargeRemaining FROM Win32_Battery");
        if (batteries.Count == 0 && ps.BatteryFlag == 128)
            return new BatteryInfo(false, 0, null, onAc, null, null, null);

        int? charge = batteries.Count > 0 ? batteries[0].Int("EstimatedChargeRemaining")
                    : ps.BatteryLifePercent <= 100 ? ps.BatteryLifePercent : null;

        // root\WMI battery classes are per battery; sum them (dual-battery ThinkPads).
        long? design = SumOrNull("SELECT DesignedCapacity FROM BatteryStaticData", "DesignedCapacity");
        long? full = SumOrNull("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity");
        long? cycles = MaxOrNull("SELECT CycleCount FROM BatteryCycleCount", "CycleCount");

        return new BatteryInfo(true, Math.Max(batteries.Count, 1), charge, onAc, design, full,
            cycles is > 0 ? (int)cycles.Value : null);
    }

    private static long? SumOrNull(string wql, string prop)
    {
        try
        {
            var values = Wmi.Query(wql, Wmi.RootWmi).Select(o => o.Long(prop)).Where(v => v is > 0).ToList();
            return values.Count > 0 ? values.Sum() : null;
        }
        catch (System.Management.ManagementException) { return null; } // class absent on this firmware
    }

    private static long? MaxOrNull(string wql, string prop)
    {
        try
        {
            var values = Wmi.Query(wql, Wmi.RootWmi).Select(o => o.Long(prop)).Where(v => v is not null).ToList();
            return values.Count > 0 ? values.Max() : null;
        }
        catch (System.Management.ManagementException) { return null; }
    }
}

/// <param name="Charging">Windows or the battery reports it charging.</param>
/// <param name="DischargeRateMw">Power drawn from the battery right now (0 on AC).</param>
/// <param name="ChargeRateMw">Power going into the battery right now. Right after plug-in it is often only a few hundred mW.</param>
public sealed record BatteryLive(int? ChargePercent, bool? OnAcPower, bool? Charging, int? DischargeRateMw, int? ChargeRateMw, long? RemainingMWh)
{
    /// <summary>Below this a reported charge rate is a charger still ramping up, or a battery that doesn't report it, not a real figure.</summary>
    public const int MinChargeRateMw = 1000;

    public double? DischargeWatts => DischargeRateMw is > 0 ? DischargeRateMw / 1000.0 : null;

    /// <summary>Charge rate in watts, or null when there isn't a meaningful one (never "0 W" while charging).</summary>
    public double? ChargeWatts => ChargeRateMw is >= MinChargeRateMw ? ChargeRateMw / 1000.0 : null;

    /// <summary>Time left at the current drain; only meaningful while unplugged.</summary>
    public TimeSpan? EstimatedRuntime => DischargeRateMw is > 0 && RemainingMWh is > 0
        ? TimeSpan.FromHours((double)RemainingMWh.Value / DischargeRateMw.Value)
        : null;
}

public static class BatteryLiveProbe
{
    /// <summary>Cheap enough to poll every second during the drain test.</summary>
    public static BatteryLive? Read()
    {
        Native.GetSystemPowerStatus(out var ps);
        if (ps.BatteryFlag == 128) return null;   // no system battery
        bool? onAc = ps.ACLineStatus switch { 0 => false, 1 => true, _ => null };
        int? percent = ps.BatteryLifePercent <= 100 ? ps.BatteryLifePercent : null;
        // Windows' own charging flag (bit 8; 255 = unknown). Some firmware leaves the WMI flag below false while charging.
        bool windowsCharging = ps.BatteryFlag != 255 && (ps.BatteryFlag & 8) != 0;

        List<System.Management.ManagementBaseObject> status;
        // WMI can also fail with COM errors while the service restarts; the power status above still stands.
        try { status = Wmi.Query("SELECT ChargeRate, DischargeRate, RemainingCapacity, Charging FROM BatteryStatus", Wmi.RootWmi); }
        catch (Exception ex) when (ex is System.Management.ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            status = [];
        }
        if (status.Count == 0) return new BatteryLive(percent, onAc, windowsCharging ? true : null, null, null, null);

        // Dual-battery laptops report one instance per pack.
        int Sum(string p) => status.Sum(s => s.Int(p) is > 0 and var v ? v : 0);
        return new BatteryLive(percent, onAc,
            Charging: windowsCharging || status.Any(s => s.Bool("Charging") == true),
            DischargeRateMw: Sum("DischargeRate"),
            ChargeRateMw: Sum("ChargeRate"),
            RemainingMWh: status.Sum(s => s.Long("RemainingCapacity") is >= 0 and < uint.MaxValue and var c ? c : 0));
    }
}

public enum ChargeState
{
    Charging,
    /// <summary>On AC but not charging with the battery at <see cref="ChargeCheck.NearlyFullPercent"/> or more: laptops don't top up a nearly full battery.</summary>
    NearlyFull,
    NotCharging,
}

/// <param name="Watts">The charge rate once it settled, or null when the battery didn't report a meaningful one.</param>
public sealed record ChargeVerdict(ChargeState State, double? Watts, int? Percent)
{
    /// <summary>Lower-case phrase for the step and the report, such as "charging at 45 W".</summary>
    public string Detail => State switch
    {
        ChargeState.Charging => Watts is { } w ? $"charging at {w:0} W" : "charging",
        ChargeState.NearlyFull => Percent >= 100
            ? "battery already full, so charging couldn't be confirmed"
            : $"battery at {Percent}%: laptops don't top up a nearly full battery, so charging couldn't be confirmed",
        _ => "Windows reports it plugged in but not charging" + (Percent is { } p ? $" (battery at {p}%)" : ""),
    };
}

/// <summary>
/// Judges a freshly plugged-in charger from battery readings taken about once a second. One reading
/// right after plug-in says little: the charge controller takes a few seconds to start, and the reported
/// charge rate a few more to climb from a few hundred milliwatts to the real figure. So any sign of
/// charging confirms it, and the rate is taken once it stops climbing.
/// </summary>
public sealed class ChargeCheck
{
    /// <summary>Readings to wait, in all, for charging to start and its rate to settle (about 12 s).</summary>
    public const int MaxReadings = 12;
    /// <summary>Once charging, readings to wait for the rate to settle before going on without it.</summary>
    public const int RateReadings = 6;
    /// <summary>At or above this, a battery that doesn't start charging is topped up, not faulty.</summary>
    public const int NearlyFullPercent = 95;
    /// <summary>Stored energy must rise by this much, on two readings in a row, to count as charging: less is gauge noise.</summary>
    public const long MinEnergyRiseMWh = 20;

    private int _readings, _chargingAt = -1, _energyRises;
    private long? _firstRemaining;
    private int? _percent;
    private double? _watts, _settledWatts;

    public bool Charging => _chargingAt >= 0;

    /// <summary>True once there is enough for a verdict.</summary>
    public bool Done => _readings >= MaxReadings || Charging && (_settledWatts is not null || _readings - _chargingAt >= RateReadings);

    /// <summary>Adds one reading (null when the battery couldn't be read this time) and returns <see cref="Done"/>.</summary>
    public bool Add(BatteryLive? b)
    {
        _readings++;
        if (b is null) { _watts = null; return Done; }
        _percent = b.ChargePercent ?? _percent;
        if (b.RemainingMWh is > 0) _firstRemaining ??= b.RemainingMWh;
        _energyRises = b.RemainingMWh >= _firstRemaining + MinEnergyRiseMWh ? _energyRises + 1 : 0;

        // Any sign counts: a charging flag, a charge rate, or stored energy going up (some firmware never sets the flag).
        bool charging = b.Charging == true || b.OnAcPower != false && (b.ChargeRateMw > 0 || _energyRises >= 2);
        if (charging && _chargingAt < 0) _chargingAt = _readings;

        // Settled once it stops climbing: two meaningful readings in a row, the second no more than 10 % up.
        // A rate still climbing when time runs out isn't reported: a low figure would understate the charger.
        double? w = Charging ? b.ChargeWatts : null;
        if (w is not null && _watts is { } previous && w <= previous * 1.1) _settledWatts = w;
        _watts = w;
        return Done;
    }

    public ChargeVerdict Verdict =>
        Charging ? new(ChargeState.Charging, _settledWatts, _percent)
        : _percent >= NearlyFullPercent ? new(ChargeState.NearlyFull, null, _percent)
        : new(ChargeState.NotCharging, null, _percent);
}

/// <summary>Raises <see cref="AcChanged"/> when the charger is plugged in or pulled out.</summary>
public sealed class ChargerWatcher : IDisposable
{
    private readonly Timer _timer;
    private bool? _last;

    /// <summary>True = on AC. Raised on a thread-pool thread.</summary>
    public event Action<bool>? AcChanged;

    public ChargerWatcher(TimeSpan? interval = null)
    {
        _last = OnAcPower();
        var every = interval ?? TimeSpan.FromMilliseconds(500);
        _timer = new Timer(_ => Tick(), null, every, every);
    }

    public static bool? OnAcPower()
    {
        Native.GetSystemPowerStatus(out var ps);
        return ps.ACLineStatus switch { 0 => false, 1 => true, _ => null };
    }

    private void Tick()
    {
        if (OnAcPower() is not { } now || now == _last) return;
        _last = now;
        AcChanged?.Invoke(now);
    }

    public void Dispose() => _timer.Dispose();
}
