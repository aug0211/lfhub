using LFHub.Engine.State;

namespace LFHub.Engine;

/// <summary>
/// Fork: while a patient's next reading is due, the hub asks Nightscout for it about once a second
/// (<see cref="PatientState.NightscoutHasNewerAsync"/>), instead of waiting some 6-7 s for Nightscout's
/// socket to announce it. Once Nightscout has it, the hub waits for the rest of the uploader's burst
/// and then does what the socket's announcement does: fetches BG, devicestatus and treatments and
/// checks the alarms at once. The socket and the 30-second tick are unchanged and catch whatever the
/// probe does not, such as a late or missed reading.
/// </summary>
public sealed partial class HubEngine
{
    /// Fork: the hub asks Nightscout for each reading itself (<c>LFHUB_PROBE_READINGS</c>, on unless "false").
    public bool ProbeReadings { get; init; }

    /// How often the hub asks while a reading is due.
    internal static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// After the reading, the uploader goes on with devicestatus and treatments for up to about
    /// 1.6 s (Trio). The fetch waits this long, so that one fetch takes the whole upload, as the
    /// socket's does, and each reading is pushed once.
    /// </summary>
    internal static readonly TimeSpan ProbeSettle = TimeSpan.FromSeconds(1.5);

    /// A question Nightscout does not answer within this is asked again at the next second.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// Outside the window, how often the loop looks whether a new one has opened.
    private static readonly TimeSpan ProbeIdle = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Starts asking for the patient's readings; <paramref name="uploaded"/> runs when Nightscout has
    /// one. Null when the hub does not ask for this patient's.
    /// </summary>
    private (CancellationTokenSource Stop, Task Loop)? StartProbe(Guid patientId, PatientState state, Action uploaded)
    {
        if (!ProbeReadings || !state.CanProbe) return null;
        var stop = new CancellationTokenSource();
        return (stop, ProbeLoopAsync(patientId, state, uploaded, stop.Token));
    }

    private async Task ProbeLoopAsync(Guid patientId, PatientState state, Action uploaded, CancellationToken ct)
    {
        // The newest reading a newer one was found after: not asked about again.
        DateTime? found = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = UtcNow;
                var wait = ProbeIdle;
                if (state.ProbeAfter(now) is { } newest)
                {
                    wait = ProbeEvery;
                    if (newest != found && await NightscoutHasNewerAsync(patientId, state, newest, ct))
                    {
                        found = newest;
                        await Task.Delay(ProbeSettle, _time, ct);
                        state.ReadingUploaded();
                        uploaded();
                        continue;
                    }
                }
                else if (state.ProbeOpensAt is { } opens && opens > now && opens - now < wait)
                {
                    wait = opens - now;
                }
                await Task.Delay(wait, _time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning("Reading probe for patient {Patient} failed: {Message}", patientId, ex.Message);
                try
                {
                    await Task.Delay(ProbeIdle, _time, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// Whether Nightscout has a reading newer than <paramref name="newest"/>; false when it does not answer.
    private async Task<bool> NightscoutHasNewerAsync(Guid patientId, PatientState state, DateTime newest,
        CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(ProbeTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            if (!await state.NightscoutHasNewerAsync(newest, linked.Token)) return false;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogDebug("Reading probe for patient {Patient}: no answer ({Error})", patientId, ex.GetType().Name);
            return false;
        }
        _log.LogInformation("Nightscout has a new reading for patient {Patient}; fetching it now", patientId);
        return true;
    }

    /// Stops asking, once the loop has ended.
    private static async Task StopProbeAsync((CancellationTokenSource Stop, Task Loop)? probe)
    {
        if (probe is not { } p) return;
        await p.Stop.CancelAsync();
        await p.Loop;
        p.Stop.Dispose();
    }
}
