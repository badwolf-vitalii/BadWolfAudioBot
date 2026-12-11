# Automatic streaming recovery

Issue #9. Recovery applies only while a user-requested stream is intended to run.

## Discord lifecycle

- Gateway reconnect/resume belongs to Discord.Net. BadWolfAudioBot does not log in or start another gateway client when the existing connection drops.
- Each voice attempt has its own cancellation token. Gateway/voice interruption cancels the current attempt and revokes its Discord playback controls. The requested stream remains active until Stop streaming, Disconnect bot, app exit, an external move to another voice channel, or a terminal failure.
- The controller waits for the previous relay and its workers to finish before joining the same guild/channel ID. Retry delays are 2, 4, 8, 16, 32 and 60 seconds, capped at 60 seconds. A session that stayed live for at least 30 seconds resets the backoff. Startup has a cooperative 45-second deadline; the pinned Discord.Net voice join has its own 15-second handshake timeout. Its uncancellable join/teardown is awaited rather than abandoned to race a subsequent join.
- The original endpoint ID or exact window/process identity is preserved. If the application's own embedded browser process is replaced, its new PID is resolved from the same WebView2 control. An unrelated window/device is never substituted. Missing capture endpoints can recover when they reappear; a closed external application window requires a new manual selection. An unavailable local monitor does not prevent voice transmission and is not replaced with another endpoint.
- Repeated notifications do not launch parallel relay tasks. An unsafe voice cleanup, missing Connect/Speak permission, a fatal gateway/voice protocol error or a terminal capture/configuration failure stops automatic attempts. For a failed voice teardown, disconnect the bot before trying again.
- The status badge displays RECOVERING during retry and LIVE after the new relay starts. Recovery attempts, delays, causes and outcomes are written to the rotating voice log. This is not proof of listener-side delivery. No PCM buffer or voice dependency changes were made.

## Spotify device recovery

Device rediscovery is independent of audio relay recovery and uses the existing serialized API gate. A missing previously selected device is retried at 2–60 second intervals; a longer Spotify Retry-After takes precedence. Permanent authorization/permission failures require intervention. The controller does not change an active track, resend a timed-out playback command, choose an unrelated active device, or create another browser profile. An actual renderer exit permits a single automatic reload until the next manual Open/Reload; a missing Connect device alone never triggers a reload. Browser-process failures that cannot be reloaded require a manual restart. Spotify device discovery may continue while Discord is stopped; it is read-only and stops on account removal or application close.

## Live smoke tests (real Discord and Spotify accounts)

Perform with an authorized account and a test voice channel. A second listener should verify actual audio, not only the sender's counters.

1. Start the intended source and confirm audio, channel, stream/local volume and quality. While the relay is live, temporarily disable the network adapter for 20–90 seconds. Observe RECOVERING, restore the adapter, and verify automatic rejoin to the same channel and same source, actual audible playback when the source provides audio, preserved settings, a single bot voice session and no overlapping sender diagnostics.
2. Repeat a network outage and press Stop streaming during backoff. Restore the network and wait beyond the next retry delay. Verify no stream restarts. Repeat with Disconnect bot and with application close. Start a new relay explicitly to confirm normal operation.
3. While running, revoke Connect or Speak permission, or move the bot to a different voice channel. Verify an actionable status and no unintended stream in the other channel. Restore permission and restart manually if necessary.
4. Disconnect the selected audio endpoint and reconnect the same endpoint. Verify no unrelated endpoint is selected. For an external application window, close the window and confirm a manual selection is required.
5. Start Spotify on the selected Web Player, then make its Connect device disappear (for example temporarily disconnect/reconnect network or reload the player manually). Verify automatic discovery of the same or uniquely matching replacement ID, no unexpected playback command and no unrelated-device selection. Revoke authorization to check the actionable error. A Spotify API failure must not stop an otherwise valid relay.
6. Confirm old Discord transport/playlist-choice buttons cannot control a recovered voice session, while new commands work for authorized members. Check the original nickname/activity cleanup on final stop.

Automated tests cover recovery serialization, retry backoff, cancellation, timeout, permanent failures, stale tokens and mocked Spotify device disappearance/ambiguity/reappearance. A real network/voice/Spotify smoke test remains necessary.

## DAVE investigation (separate from relay recovery)

The logs identify the actual loaded nightly as 3.20.2-nightly.20261111.899, source commit 5483f10788e6c31312b2ecc8c59c7f5198312824. Its [DaveSessionManager.OnBinaryMessageAsync](https://github.com/discord-net/Discord.Net/blob/5483f10788e6c31312b2ecc8c59c7f5198312824/src/Discord.Net.WebSocket/Audio/DaveSessionManager.cs#L99-L135) reads the sequence in big-endian order, but parses the two-byte transition IDs for MLS Announce Commit Transition (29) and MLS Welcome (30) with BitConverter.ToUInt16 (host byte order). The [official DAVE protocol](https://github.com/discord/dave-protocol/blob/main/protocol.md) specifies these binary uint16 transition IDs using the protocol's network-order serialization. On Windows x64, bytes 00 16 decode as 5632 with the host-order read rather than 22. This matches the observed preparation of transition 5632 followed by an unexpected transition 22 on 9 December 2026.

The likely upstream correction is to read both transition IDs with BinaryPrimitives.ReadUInt16BigEndian and test nonzero IDs through prepare/execute. This explains the specific ID mismatch; it does not establish that DAVE caused the observed gateway disconnects or every decryption warning. The pinned Discord.Net and libdave versions remain unchanged in this issue; a dependency fix requires its own upstream verification and real voice compatibility tests.
