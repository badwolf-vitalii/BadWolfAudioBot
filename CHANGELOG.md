# Changelog

## 0.8.0

### Automatic Discord streaming recovery
- Restore an explicitly started stream after unexpected gateway, voice or transport failures. Wait for Discord.Net's gateway reconnect and previous relay cleanup before rejoining the original voice channel.
- Use one cancellable recovery operation with bounded startup deadlines and exponential retry delays of 2–60 seconds. Preserve the selected source, streaming volume, local monitoring settings and streaming-quality profile; never substitute an unrelated channel or audio source.
- Cancel recovery on intentional Stop streaming, Disconnect bot or application exit. Stop automatic attempts on terminal failures or unsafe teardown, with actionable diagnostics.
- Display RECOVERING during reconnect attempts and LIVE after relay startup. Log failure causes, retry delays, cancellation and outcomes. Invalidate controls belonging to the previous voice session.

### Spotify Connect recovery
- Rediscover the previously selected Connect device independently of Discord streaming, including unambiguous device-ID changes. Retry temporary discovery failures with capped backoff and respect Spotify rate limits.
- Preserve the existing browser profile and authorization. Allow one automatic reload after a renderer exit, but do not reload repeatedly just because a Connect device is missing.
- Keep discovery read-only: do not replay uncertain playback requests, start unexpected playback or select an unrelated device.

### Verification and upgrade notes
- Add recovery lifecycle, cancellation, timeout, retry, stale-session and Spotify device-discovery regression tests. Document the [live recovery smoke tests](docs/stream-recovery.md).
- Recovery applies only to a previously requested stream. Manual Stop, Disconnect and application exit still end streaming.
- The PCM buffer configuration and pinned voice dependencies are unchanged. The DAVE transition-ID byte-order mismatch is documented separately; it is not established as the cause of the disconnections and is not fixed by this release.
- No new Spotify permissions or database migration are required for automatic recovery. Actual network-outage and voice/Spotify recovery require a live smoke test; automated tests do not establish listener-side delivery.

## 0.7.0

### Telegram and Spotify Liked Songs
- Add optional Telegram integration in a dedicated tab. Share a direct Spotify track link in a private bot chat to save the exact track to the connected Spotify account's Liked Songs; report whether it was added or already saved.
- Restrict library changes to explicitly authorized Telegram user IDs. Support user-ID discovery with /start, encrypted token persistence through Windows DPAPI, automatic startup when enabled, and cancellation on stop or exit.
- Keep Telegram independent of Discord voice connectivity, active playback and Connect device selection. Retry transient Telegram polling failures and keep credentials out of diagnostics.
- Add Discord `/playlist name:Liked Songs` to read the saved-track library, skip local or explicitly unplayable tracks, and request playback using the ordered distinct track URIs without creating a mirror playlist.

### Album playback
- Extend Discord `/playlist name:` to resolve albums as well as playlists, including direct Spotify album links and URIs, artist/title searches, and an explicit `album:` search prefix.
- Keep exact account playlist matches ahead of catalog searches; offer typed playlist/album choices with artist or owner, release year when available, and existing one-use selection buttons.
- Play the full native album context and preserve per-user playlist management and existing authorization checks.

### Build and verification
- Add a repository-level `global.json` selecting stable .NET 8 SDKs so an ancestor SDK configuration or a newer .NET installation does not select an incompatible SDK.
- Extend automated coverage for Telegram authorization and polling, library membership and playback, album search and selection, encrypted settings, and the WPF interface.

### Upgrade notes
- Reauthorize Spotify once via **Forget account → Connect Spotify** if the existing authorization lacks `user-library-read` and `user-library-modify`. Existing Discord playlist permissions are retained.
- Reconnect the Discord bot to refresh the guild command descriptions. Existing `/like` and `/unlike` still manage personal Discord playlists, not Liked Songs.
- Configure Telegram in the new tab if desired. It is disabled by default; no Telegram credentials are required for ordinary Discord playback.
- Ensure a stable .NET 8 SDK is installed and supported by your Visual Studio version. The project still targets .NET 8; no new database schema migration is required.
- Liked Songs playback uses an ordered track list rather than a native playlist context; Spotify may impose request size or queue limits.

## 0.6.1

- Make the Discord `/play` song argument optional. Without a song, resume the current Spotify playback context; with a title, artist, track link or URI, retain the existing search or exact-track playback behavior.
- Retire the redundant `/resume` slash command and remove it automatically during command registration in the selected guild, without removing unrelated commands.
- Preserve playback controls, context-menu actions, selected-device and active voice-channel authorization checks. Resume-only `/play` calls do not create new track-request history entries.
- Update command documentation, the desktop command status, and regression tests for optional arguments, command retirement, playback resumption and authorization.

### Upgrade notes
- Reconnect the bot to refresh the selected guild's slash commands. Use `/play` without arguments instead of `/resume`.
- No additional Spotify authorization or database migration is required.

## 0.6.0

### Audio streaming stability
- Replace the small PCM FIFO with a bounded 2-second buffer and actual audio prebuffering before playback. Add four persistent streaming profiles: Low latency (100 ms), Balanced (250 ms), Stable (500 ms, default), and Maximum stability (1,000 ms).
- Use a dedicated audio sender with monotonic 20 ms deadlines, a Windows high-resolution waitable timer with a cancellable fallback, and best-effort MMCSS registration for capture, local monitoring, and transmission.
- Compensate small capture/sender clock differences, fade audio on underrun and recovery, and trim excessive backlog with a blended transition to keep latency bounded.
- Retain 48 kHz stereo PCM, Opus music encoding, the voice-channel bitrate limit, DAVE encryption, independent local monitoring and guarded UDP shutdown.

### Diagnostics
- Show live buffer occupancy, underruns, discarded PCM, WASAPI discontinuities, scheduler and send timing, drift correction, and timing/priority availability. Retain the final session snapshot and write periodic summaries to the rotating local voice log.
- Observe actual local UDP audio sends, errors, RTP sequence/timestamp discontinuities and inter-packet timing. Classify incoming RTP and RTCP-like headers without decoding encrypted report bodies or logging audio payloads.
- Measure UDP round-trip latency independently of Discord.Net using matched legacy keepalive echoes and optional diagnostic pings when those echoes are unavailable. Distinguish stale or unavailable measurements from zero latency, and distinguish local send jitter and WebSocket RTT from UDP RTT variation.
- Aggregate repetitive bare incoming Malformed Frame debug messages while preserving exceptions and warnings.
- Extend automated coverage for buffer recovery, bursty capture, clock drift, timing, UDP lifecycle and packet diagnostics, settings persistence, and WPF regressions.

### Upgrade notes
- Stable (500 ms) is the default for existing settings without a saved streaming profile. Stop the stream before changing the profile.
- Prefer Ethernet where practical. The sender-side buffer cannot compensate for downstream packet loss or network jitter. Local send success and diagnostic ping replies do not establish listener-side media delivery.
- Keep the existing Opus encoder configuration: expected packet-loss hint 30%, inband FEC disabled. No additional Spotify authorization or database migration is required.

## 0.5.1

- Preserve Spotify search-box focus, text and selection during background playback-state requests and browser navigation. Keep the editor enabled while preventing playback execution until the controller is ready.
- Automatically fit the embedded Spotify Web Player to the available viewport. Add manual zoom out/in and Auto fit controls, keep the toolbar accessible and limit expanded API settings height in shorter windows.
- Add Like and Unlike buttons in a second row of reusable Discord playback controls. They add or remove the actual current track from the requesting member's personal Spotify playlist without changing playback, reusing existing permission, device and session checks.
- Extend WPF and WebView2 regression coverage for focus, viewport fitting, manual zoom, navigation and personal playlist button actions.

## 0.5.0

- Store authorized Discord track and playlist playback requests in a local SQLite database at `%LOCALAPPDATA%/BadWolfAudioBot/music.db`, with caller/server/channel identity, UTC timestamps, original query, resolved media and outcome. Preserve existing history and playlist bindings through schema migration.
- Change `/like` to add the current track to the caller's personal Spotify playlist on the authorized controller account. Add `/unlike` to remove it. Create private playlists when needed, prevent duplicate tracks, and bind playlists to stable Discord user and Spotify account IDs instead of relying on changing display names. Existing Liked Songs are no longer modified.
- Add `/playlist` to play the caller's playlist, another member's playlist using the native Discord user picker, or a Spotify playlist by name, link or URI. Search the account library first, then the first ten catalog results. Start playback of the full playlist context on the selected Connect device.
- Offer up to five numbered choices for ambiguous playlist searches, preserving native Spotify link previews and adding one-use Play/Cancel buttons valid for five minutes. Recheck authorization, the original streaming session and Spotify device before playback.
- Add `/shuffle` and `/repeat` with toggle/cycle, explicit setting and read-only status options. Report actual modes in `/nowplaying`; verify the selected device and distinguish confirmed changes from accepted requests awaiting confirmation.
- Add guild-scoped user context commands: Play / Resume, Pause, Next, Previous, Toggle Shuffle, Cycle Repeat and Playback status. Restrict execution to the bot target and authorized participants in its active voice channel; availability of the Apps submenu depends on the Discord client.
- Add reusable Prev, Next, Play and Pause buttons to successful Discord transport replies. Update the same private message after each action, renew the controls for 30 minutes and reject repeated/stale message revisions. Remove the redundant `/stop` slash command and retire its existing guild registration; the desktop Stop streaming control is unchanged.
- Improve Spotify HTTP 403 diagnostics to identify the failing API stage, known missing scopes and recognized restrictions without exposing raw responses. Explicit Spotify connection requests a fresh consent dialog.
- Extend automated coverage for SQLite persistence/migration, playlist ownership and account isolation, playlist resolution and playback, interactive selections, transport controls, mode changes, authorization checks and API errors.

### Upgrade notes

- Reauthorize Spotify once via **Forget account → Connect Spotify** to grant `playlist-read-private`, `playlist-modify-private` and `playlist-modify-public`. The old `user-library-modify` scope is no longer requested.
- Reconnect the bot to register the new commands and remove the obsolete `/stop` command in the selected guild.
- The SQLite database is local and unencrypted; it contains identifiers and request history, not tokens or audio. Inform participants of history collection and back it up while the application is closed.
- Public playlist availability and playback depend on Spotify API access, content restrictions and the account/device. Live Discord components and Spotify playback still require manual end-to-end verification.

## 0.4.0

- Independent Discord stream and local-monitor volume, including separate mute states and bounded PCM queues. Optional local monitoring for a dedicated output-device capture source, with same-endpoint feedback protection and non-fatal monitor errors.
- Persist capture mode, endpoint IDs, local-monitor preferences, both volumes, Discord server/channel IDs, the Discord command opt-in and the selected Spotify Connect device. Preserve existing encrypted credentials and browser profile.
- Optional guild-scoped Discord slash commands: `/play`, `/like`, `/nowplaying`, `/stop`, `/pause`, `/resume`, `/next`, `/prev`, `/volume`, `/volumeup` and `/volumedown`. Restrict access to participants in the bot's active voice channel when enabled.
- Play exact Spotify track links or URIs as well as text search results. Save the actual current track on the selected device to Liked Songs using the authorized account; existing authorizations may require renewed consent for `user-library-modify`.
- Display the current artist and track in the bot's server nickname and Listening activity while streaming. Show paused state, elapsed/total time and a text progress bar through `/nowplaying`. Verify the selected playback device, avoid redundant Discord updates, back off on Spotify rate limits, and restore the original nickname and clear the activity on stream end (best effort if Discord is unavailable).
- Move Start/Stop streaming into the shared responsive header, and arrange Spotify account and Connect device settings in two columns.
- Extend the local synthetic-tone diagnostic to compare captured audio at several Windows session-volume levels and restore the original mixer state afterwards.
- Extend audio, Spotify API and WPF regression coverage for persistent preferences, volume separation, link playback, library permissions, command access, metadata cleanup and responsive layouts.

## 0.3.0

- Single .NET 8 WPF application with Audio relay and Spotify tabs, shared light/dark theme, compact header and custom multiresolution Windows application icon.
- Discord voice relay for selected output devices and application process trees, with bounded PCM buffering, Opus encoding and pinned DAVE-compatible native libraries.
- Persistent encrypted Discord token, theme and streaming volume; default selection of the current application window and retention of valid manual source choices.
- Embedded official Web Player with persistent browser profile; optional personal Spotify API search and playback controls, visible transport toolbar and saved encrypted OAuth authorization.
- Automatic Spotify Connect refresh at startup and after browser navigation, bounded registration follow-up and one device-command retry on a matching replacement after HTTP 404.
- Local WebView2 synthetic-tone diagnostics, account/device discovery logs and Windows, audio and API regression coverage.
- No automatic playback or streaming at launch; only transmit audio you have permission to share.
