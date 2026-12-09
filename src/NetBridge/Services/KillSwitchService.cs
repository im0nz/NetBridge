using System;
using System.Threading;
using System.Threading.Tasks;
using NetBridge.Models;

namespace NetBridge.Services;

/// <summary>
/// Watches the active tunnel every 1.5 s. If it drops, sharing is paused immediately so the real
/// IP is never exposed to connected devices; it resumes automatically once the tunnel is healthy again.
/// </summary>
public sealed class KillSwitchService
{
    private CancellationTokenSource? _cts;
    public bool Tripped { get; private set; }
    public event Action<bool>? TrippedChanged;

    public void Start(VpnDetectorService detector, VpnSource src, Func<bool> tunnelAlive, Func<bool> enforce,
                      Func<Task> pause, Func<Task> resume)
    {
        Stop();
        Tripped = false;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(detector, src, tunnelAlive, enforce, pause, resume, ct));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        Tripped = false;
    }

    private async Task LoopAsync(VpnDetectorService det, VpnSource src, Func<bool> tunnelAlive, Func<bool> enforce,
                                 Func<Task> pause, Func<Task> resume, CancellationToken ct)
    {
        int tick = 0, probeFails = 0, healthyStreak = 0;
        bool probeOk = true, paused = false;
        Task<VerifyResult>? probe = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1500, ct);
                bool alive = det.IsAlive(src) && tunnelAlive();

                if (probe == null && ++tick % 4 == 0)
                {
                    var pc = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pc.CancelAfter(5000);
                    probe = det.VerifyAsync(src, pc.Token);
                }
                if (probe is { IsCompleted: true })
                {
                    var r = await probe;
                    probe = null;
                    probeFails = r.Ok ? 0 : probeFails + 1;
                    probeOk = probeFails < 2;
                }

                bool healthy = alive && probeOk;

                if (!Tripped && !healthy)
                {
                    Tripped = true;
                    healthyStreak = 0;
                    if (enforce()) { try { await pause(); paused = true; } catch (Exception ex) { Log.Info("pause: " + ex.Message); } }
                    TrippedChanged?.Invoke(true);
                }
                else if (Tripped && healthy)
                {
                    if (++healthyStreak >= 2)
                    {
                        try
                        {
                            if (paused) await resume();
                            paused = false;
                            Tripped = false;
                            healthyStreak = 0;
                            probeFails = 0;
                            TrippedChanged?.Invoke(false);
                        }
                        catch (Exception ex) { Log.Info("resume: " + ex.Message); healthyStreak = 0; }
                    }
                }
                else if (Tripped) healthyStreak = 0;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Info("killswitch: " + ex.Message); }
        }
    }
}
