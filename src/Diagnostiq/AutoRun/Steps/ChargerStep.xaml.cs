using Diagnostiq.Core;
using Diagnostiq.Core.Hardware;
using Diagnostiq.Core.Testing;

namespace Diagnostiq.AutoRun.Steps;

/// <summary>
/// Unplug and plug the charger back in; passes by itself once both are seen and the battery
/// charges (or is too full to start). Also the reminder to reconnect after the drain test.
/// </summary>
public partial class ChargerStep : StepView
{
    private ChargerWatcher? _watcher;
    private bool _sawUnplug, _sawPlug, _finishing;
    private int _plugs;
    private ChargeVerdict? _verdict;

    public ChargerStep() => InitializeComponent();

    public override string Id => TestIds.Charger;
    public override string Title => "Charger";

    public override bool IsApplicable(AutoRunContext ctx) => ctx.Snapshot.Battery.Value?.Present == true;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        bool onAc = ChargerWatcher.OnAcPower() == true;
        _sawUnplug = !onAc;   // still unplugged from the battery drain test: that counts
        Refresh();
        if (!Ctx.LiveDevices) return Task.CompletedTask;
        _watcher = new ChargerWatcher();
        _watcher.AcChanged += ac => Dispatcher.BeginInvoke(() => OnAcChanged(ac));
        return Task.CompletedTask;
    }

    private async void OnAcChanged(bool onAc)
    {
        if (!onAc)
        {
            _sawUnplug = true;
            if (!_finishing)
            {
                // Unplugged again after "not charging" (a cable check): start the plug-in half over.
                _sawPlug = false;
                _verdict = null;
                Ctx.Suggest(null);
            }
            Refresh();
            return;
        }
        if (!_sawUnplug) return;   // plugged in before being unplugged: nothing new
        _sawPlug = true;
        int plug = ++_plugs;
        PlugText.Text = "Checking that it charges…";
        Refresh();

        // The step ended while waiting (its verdict is already in), or the charger was pulled or replugged meanwhile.
        bool Stale() => _watcher is null || plug != _plugs || !_sawPlug;

        // Give the charge controller time to start and the charge rate time to settle (see ChargeCheck).
        var check = new ChargeCheck();
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            if (Stale()) return;
            var reading = await Task.Run(ReadBattery);
            if (Stale()) return;
            bool wasCharging = check.Charging;
            if (check.Add(reading)) break;
            if (check.Charging && !wasCharging) PlugText.Text = "Charging. Measuring the charge rate…";
        }
        _verdict = check.Verdict;
        Refresh();
    }

    /// <summary>WMI can refuse mid-replug (or while its service restarts); that just means no reading this time.</summary>
    private static BatteryLive? ReadBattery()
    {
        try { return BatteryLiveProbe.Read(); }
        catch (Exception ex) when (ex is System.Management.ManagementException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private void Refresh()
    {
        UnplugIcon.State = _sawUnplug ? CheckState.Pass : null;
        UnplugText.Text = _sawUnplug ? "Detected." : "Waiting…";
        // A battery too full to start charging isn't a charger fault.
        bool charging = _verdict is not null && _verdict.State != ChargeState.NotCharging;
        PlugIcon.State = _verdict is null ? null : charging ? CheckState.Pass : CheckState.Warn;
        if (_verdict is not null) PlugText.Text = char.ToUpperInvariant(_verdict.Detail[0]) + _verdict.Detail[1..] + ".";
        else if (!_sawPlug) PlugText.Text = "Waiting…";

        Instruction.Text = !_sawUnplug ? "Unplug the charger."
                         : !_sawPlug ? "Now plug the charger back in."
                         : charging ? "The charger works."
                         : _verdict is null ? "Plugged in."
                         : "Plugged in, but not charging. Check the connector and cable, or try another outlet. " +
                           "A battery charge limit set in the maker's app or the BIOS also stops charging. " +
                           "If it still won't charge, choose Fail (top right).";

        if (_sawUnplug && _sawPlug && _verdict is not null)
        {
            // Not charging is only suggested: replugging after a cable check can still turn it into a pass.
            if (charging && !_finishing) { _finishing = true; Ctx.Suggest(TestOutcome.Pass); _ = FinishSoonAsync(); }
            else if (!charging) Ctx.Suggest(TestOutcome.Fail);
        }
    }

    private async Task FinishSoonAsync()
    {
        var judge = Ctx.JudgeCurrentStep();   // not whatever step is showing in 2 s
        await Task.Delay(TimeSpan.FromSeconds(2));
        judge(TestOutcome.Pass);
    }

    protected override string? Detail(TestOutcome outcome) => outcome switch
    {
        TestOutcome.Pass => _verdict is null ? "Charger works." : $"Unplug and plug-in detected; {_verdict.Detail}.",
        TestOutcome.Fail => _verdict is not null ? $"Charger problem: {_verdict.Detail}." : "The charger wasn't detected.",
        _ => null,
    };

    public override void Cleanup()
    {
        _watcher?.Dispose();
        _watcher = null;
    }
}
