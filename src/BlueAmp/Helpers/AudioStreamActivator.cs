using BlueAmp.Interop;
using BlueAmp.Services;

namespace BlueAmp.Helpers;

/// After AudioPlaybackConnection.OpenAsync() succeeds, the phone won't start
/// streaming until it receives an AVRCP volume command from the PC. This class
/// sends a 1% invisible volume nudge to trigger that handshake.
///
/// Threading: call it on the UI thread. Its awaits deliberately resume there, so
/// every Core Audio (COM) call below stays on the UI thread like the rest of the app.
internal static class AudioStreamActivator
{
    private const int MaxTries = 8;
    private const int TryIntervalMs = 400;

    public static async Task ActivateAsync(string deviceFriendlyName, DiagnosticService diag, CancellationToken ct = default)
    {
        // The audio endpoint may take a moment to register after OpenAsync() completes
        AudioEndpoint? endpoint = null;
        int tries = 0;
        try
        {
            while (tries < MaxTries && !ct.IsCancellationRequested)
            {
                await Task.Delay(TryIntervalMs, ct);
                tries++;
                endpoint = AudioDevices.FindActiveRenderByName(deviceFriendlyName);
                if (endpoint is not null) break;
            }
        }
        catch (OperationCanceledException) { return; }   // connection replaced or closed
        catch (Exception ex)                              // audio service unavailable
        {
            diag.Warn("Stream start nudge skipped — couldn't look up the audio endpoint", ex.Message, "A2DP");
            return;
        }

        if (ct.IsCancellationRequested) { endpoint?.Dispose(); return; }

        if (endpoint is null)
        {
            // Normal on many PCs: in A2DP-sink mode Windows often exposes no render
            // endpoint named after the phone, and most phones stream without the nudge.
            diag.Info($"No audio endpoint named \"{deviceFriendlyName}\" after {tries} tries — stream start nudge not sent",
                      tags: ["A2DP"]);
            return;
        }

        diag.Info($"Audio endpoint for \"{deviceFriendlyName}\" found after {tries} {(tries == 1 ? "try" : "tries")}",
                  tags: ["A2DP"]);

        try
        {
            if (!endpoint.TryGetVolumeScalar(out float vol))
            {
                diag.Warn("Stream start nudge skipped — the endpoint's volume couldn't be read", tags: ["A2DP"]);
                return;
            }

            // Unmute if muted (can happen on first-ever connection to a device)
            if (endpoint.IsMuted)
            {
                endpoint.SetMute(false);
                diag.Info("Endpoint was muted — unmuted it", tags: ["A2DP"]);
            }

            // Send a 1% volume dip — invisible to the user, triggers AVRCP
            // SET_ABSOLUTE_VOLUME, which causes the phone to begin streaming
            endpoint.SetVolumeScalar(Math.Max(0f, vol - 0.01f));
            // Once dipped, always restore — a cancel landing in this window used to
            // leave the volume 1% lower every time it happened.
            try { await Task.Delay(200, ct); }
            catch (OperationCanceledException) { }
            endpoint.SetVolumeScalar(vol);

            diag.Info($"Stream start nudge sent (volume {vol:P0} dipped 1% and restored)", tags: ["A2DP"]);
        }
        catch (Exception ex)
        {
            // best-effort — never fail the connection over this
            diag.Warn("Stream start nudge failed", ex.Message, "A2DP");
        }
        finally { endpoint.Dispose(); }
    }
}
