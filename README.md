<img src="src/BadWolfAudioBot/Assets/BadWolfAudioBot.svg" alt="BadWolfAudioBot icon" width="96" align="right"/>

# BadWolfAudioBot

**Version 0.8.0** · Windows x64 · .NET 8 / Visual Studio 2022

A Windows desktop application and Discord bot that streams real-time audio from selected playback devices or applications to Discord voice channels.

## Features

- Application / Window: capture the selected window's audio process tree, not an individual browser tab. For BadWolfAudioBot's own main window, the embedded browser's process root is resolved from WebView2 at stream start. Stops if the selected window or audio process closes.
- Output device: capture an active playback endpoint, including headphones and speakers. All audio on it can be shared, including notifications and calls; avoid feedback.
- Modern WPF interface with light and dark themes, a compact header, a custom Windows application icon, a connection/streaming indicator, and always-visible start/stop controls. Theme, streaming and local-monitor volumes (including mute), selected Discord server/channel, selected capture mode and endpoint IDs, and the optional Discord command permission are remembered between normal application restarts.
- Bot token is remembered after a successful connection using Windows DPAPI (current-user scope), not plaintext. Use **Forget token** while disconnected to remove the locally saved credential.
- 48 kHz stereo PCM and Opus transmission, with a bounded 2-second capture FIFO, selectable prebuffering, clock-drift compensation, short fades on recovery and a dedicated paced sender.
- Optional Discord slash commands for Spotify playback, direct track links, personal and public playlists, albums, Liked Songs, shuffle, repeat, current-track progress and relay volume; live track nickname and Listening activity during streaming.
- Optional Telegram bot to save shared Spotify track links to the authorized account's native Liked Songs, with duplicate detection, an explicit user allowlist and an encrypted, persistent bot token.
- Interactive playlist and album selection with Spotify previews, reusable playback buttons in private Discord replies, and transport/mode actions in the bot's Apps context menu.
- Local SQLite history of authorized Discord play requests and persistent per-user Spotify playlist bindings.
- Independent Discord streaming and local-monitor volume with optional monitoring of a dedicated output-device source. No microphone, recording or FFmpeg; a separately installed virtual audio cable is optional for isolated endpoint routing. Spotify personal playback controls do not start audio capture. Only share audio you have permission to transmit.

## Requirements

- Windows 11 x64 recommended; device mode can work on Windows 10, while process loopback requires Windows build 20348 or later.
- Microsoft Edge WebView2 Evergreen Runtime for the embedded personal Web Player.
- .NET 8 SDK / Visual Studio 2022 (17.8 or later, using an SDK supported by the installed Visual Studio version) with .NET desktop development. The repository-level `global.json` selects the latest installed stable .NET 8.0 SDK feature band; newer .NET major versions installed on the same machine do not override it.
- Discord.Net `3.20.2-nightly.20261111.899` (official development build from November 11, 2026) and NAudio.Wasapi 2.2.1. The stable 3.20.2 release predates the [DAVE MLS user-ID validation fix (upstream PR #3288)](https://github.com/discord-net/Discord.Net/pull/3288). This pinned nightly contains that fix; `src/NuGet.Config` automatically restores Discord.Net packages from its official BaGet feed and other packages from NuGet.org. No manual feed configuration is required. Replace the nightly with a stable release that includes the fix when available. Application capture uses the Windows ActivateAudioInterfaceAsync API directly.
- Windows x64 voice libraries are provisioned automatically: [OpusSharp.Natives 1.6.1.4](https://www.nuget.org/packages/OpusSharp.Natives/1.6.1.4), [libsodium 1.0.22](https://www.nuget.org/packages/libsodium/1.0.22) and [Discord libdave 1.2.2](https://github.com/discord/libdave/releases/tag/v1.2.2/cpp). **Native ABI compatibility:** Discord.Net.Dave still expects the 1.2.x signatures of `daveSessionProcessProposals` and `daveSessionProcessWelcome`. [libdave 1.3.0 changed these signatures](https://github.com/discord/libdave/commit/6bc06a0a32badf6fe2114da081fc552621c24b34); do not upgrade the native DLL until the managed bindings support the new ABI. The application rejects the incompatible ABI before connecting to voice. The build downloads the pinned libdave archive into `obj/` and verifies its SHA-256 digest. The DLLs are copied to the build and publish directories; no manual copying is needed. Internet access is required for the initial restore/build. If Windows cannot load a native dependency, install the [Microsoft Visual C++ x64 Redistributable](https://aka.ms/vc14/vc_redist.x64.exe) and rebuild.

## Setup

1. Create a bot in the [Discord Developer Portal](https://discord.com/developers/applications).
2. Install it to your server with View Channel, Connect and Speak permissions in the desired channel. Include the `applications.commands` scope for slash commands and grant Change Nickname for automatic track nicknames.
3. Open src/BadWolfAudioBot.sln in Visual Studio or run:

       dotnet build src/BadWolfAudioBot.sln -c Release
       dotnet run --project src/BadWolfAudioBot

   The executable and native DLLs are in `src/BadWolfAudioBot/bin/Release/net8.0-windows/win-x64/` for Release builds.

4. Enter the bot token and press **Connect bot**. The first successful connection stores it encrypted for your Windows account in `%LOCALAPPDATA%/BadWolfAudioBot/settings.json`. On subsequent launches the password field is populated automatically; press **Connect bot** when ready. An explicitly configured `DISCORD_BOT_TOKEN` environment variable takes precedence over the stored token. Never commit or share the token or settings file. **Forget token** removes the saved token but does not revoke it in Discord or change environment variables.
5. Select the server, channel and audio source, then press Start streaming.
6. Press Stop streaming before switching sources. Closing the app stops capture and attempts to disconnect.

## Troubleshooting

If Visual Studio reports `MSB4236` (`Microsoft.NET.Sdk` could not be found), verify the installed .NET SDKs with `dotnet --list-sdks`, then run `dotnet --version` from the repository root or `src`. The repository's `global.json` selects .NET 8 SDKs (minimum 8.0.100, `latestFeature` roll-forward within .NET 8.0, no prerelease SDKs), overriding a conflicting ancestor `global.json` such as one in the Windows user profile. Install a supported .NET 8 SDK and update Visual Studio 2022 if the selected feature band requires a newer IDE. Restart Visual Studio after changing SDK configuration. The file selects a build SDK; it does not install one or change other repositories.

If output-device capture works but window capture is silent, stop streaming and pause all other audio in BadWolfAudioBot. In **Audio relay**, choose **Test window audio**, then click the native **Play test tone** button at the bottom of the dialog once the page is ready. If browser playback needs a browser click, use **Play in browser** inside the local test page. The dialog checks navigation success and reports errors rather than claiming that an empty page is ready. The isolated local WebView2 serves its test document from memory, blocks external requests, generates a 440 Hz tone, and compares WASAPI process-loopback capture of the WPF owner PID and the isolated browser PID concurrently. It does not navigate to any media service, change the normal browser profile, record audio or transmit it to Discord. The dialog displays PCM byte count and peak level for both process roots, then compares the isolated test browser's captured signal at Windows audio-session volumes of 100%, 25%, 0% and a repeated 100% reference. The probe temporarily adjusts only sessions belonging to the isolated test browser profile, restores their original volume and mute state (including on cancellation), and never changes the endpoint's master volume. Results are written to `voice.log`. This is a local synthetic-tone diagnostic, not a local-volume control for the normal player. For the ordinary window list, the application's own main window uses its embedded browser's audio process group once the browser is loaded. Other sources and the Windows protected-media policy are unchanged. A successful test demonstrates capture of unprotected WebView2 audio only; it does not establish that all browser media can be captured.

If restore reports `NU1100` for `Microsoft.Web.WebView2`, reload the solution after pulling the updated `src/NuGet.Config`. The repository clears inherited disabled-source entries and maps WebView2 to NuGet.org, not Discord.Net. From the repository root, an explicit restore using only the repository configuration is available:

    dotnet restore src/BadWolfAudioBot.sln --configfile src/NuGet.Config --force --no-cache

If this fails, inspect the restore output and verify access to `https://api.nuget.org/v3/index.json`. Do not remove package source mapping or add untrusted feeds. The WebView2 NuGet SDK and the installed WebView2 Runtime are separate dependencies.

If restoring after an update, reload the solution and rebuild so the patched Discord.Net WebSocket and DAVE assemblies are both used. A repeated `Welcome message lists unrecognized user ID` followed by voice close code 4021 indicates the known upstream MLS validation bug, not missing bot permissions. The log now records the loaded managed Discord.Net assembly versions at login.

### Streaming quality and audio diagnostics

Before starting a stream, select **Streaming quality** on the Audio relay tab:

| Profile | Target captured audio |
| --- | ---: |
| Low latency | 100 ms |
| Balanced | 250 ms |
| Stable (default) | 500 ms |
| Maximum stability | 1,000 ms |

The profile is remembered on normal close. Stop streaming before changing it. Existing installations without a saved profile use Stable (500 ms). Start with this profile and prefer a wired Ethernet connection where available; increasing the PCM buffer cannot repair packet loss or jitter after the audio leaves the sender. The target adds buffering latency, not a change to the Opus bitrate. The sender waits for the selected amount of actual PCM while sending silence, keeps 20 ms stereo packets at 48 kHz, gently compensates capture-clock drift (bounded to approximately ±0.52%), and re-buffers with short fades on underrun. The FIFO is capped at 2 seconds; if buffered audio exceeds the target by more than 250 ms, the relay discards excess old audio and blends the transition rather than allowing latency to grow. The local monitoring branch remains independently buffered and does not inherit the selected stream latency. MMCSS and high-resolution timing are best effort; the diagnostic panel reports availability.

**Stream diagnostics** reports the current buffer, underrun events, dropped PCM duration, WASAPI discontinuities, late sender frames, estimated missed periods, maximum scheduler delay and send time, clock correction, Opus bitrate and Discord UDP round-trip latency. Counters are cumulative for the current session; the final snapshot remains visible after stopping. Playback pauses or missing source audio can legitimately trigger buffering, so an underrun alone does not establish a network fault. UDP diagnostics independently count successful local RTP sends, sequence/timestamp discontinuities, local send interval variation and gaps, incoming RTP and RTCP-like packet headers, unknown datagram sizes, legacy keepalive echoes and best-effort UDP diagnostic ping replies. The additional 8-byte ping uses the community-documented Discord UDP ping format and runs at most once every five seconds, on the existing keepalive path after audio starts, only when legacy echoes are unavailable. Existing keepalives, DAVE encryption and UDP shutdown semantics are retained. The diagnostic ping is optional; unsupported or unanswered probes are not treated as voice failures. RTT is shown as n/a until an actual measurement is available and after it becomes stale. Voice WebSocket RTT and UDP RTT variation are separate from local send jitter. Local sends and probe timeouts do not measure media delivery or listener-side loss/jitter. RTCP report bodies can be encrypted; their loss/jitter fields are not decoded. Repeated bare incoming Malformed Frame debug messages are aggregated (first, then every 100th); exceptions and warnings remain intact. The pinned Discord.Net Opus encoder sets an expected packet-loss hint of 30% but does not enable inband FEC; the music codec and hint are unchanged, and the hint is not a measured loss rate. No raw datagrams, keys or audio are logged by this diagnostic. The existing `voice.log` records a snapshot approximately every ten seconds and a final summary; no per-frame disk writes or audio recordings are made. If glitches persist, compare Stable and Maximum stability using the same source, and review the statistics alongside the timestamps of the audible glitches. A clean sender log does not rule out downstream network or listener-side issues.

If the relay loses its Discord gateway or voice connection unexpectedly, it enters **RECOVERING** and retries the original channel and audio source with exponential delays (2–60 seconds). It waits for Discord.Net's gateway reconnect and tears down the old sender before attempting a new voice session. **Stop streaming**, **Disconnect bot** and closing the application cancel the streaming intent; a new stream is never started after those actions. Volume, local-monitor configuration and the selected streaming profile are retained. If the original external window has closed or permission is missing, start again after correcting the source or configuration. A failed voice teardown requires disconnecting the bot before another start. See [recovery details and live smoke tests](docs/stream-recovery.md).

If a voice connection fails or disconnects, check the local diagnostic log at `%LOCALAPPDATA%/BadWolfAudioBot/Logs/voice.log` (with one rotated backup). It records connection and voice errors, not audio or the bot token. Review it before sharing because it may contain channel/server IDs and network addresses.

## Tests

Run the PCM buffer, streaming recovery lifecycle/backoff/cancellation, drift/pacing, UDP lifecycle, packet diagnostics and settings smoke tests (uses localhost only, no Discord credentials; DPAPI tests run on Windows):

    dotnet run --project src/tests/BadWolfAudioBot.AudioTests -c Release

On Windows x64, run the WPF theme, tab-state, saved preferences, responsive layout, Discord command/component and metadata lifecycle UI smoke tests:

    dotnet run --project src/tests/BadWolfAudioBot.UiTests -c Release
    dotnet run --project src/tests/BadWolfAudioBot.UiTests -c Release -- --startup-spotify

Run the Spotify API, authorization, personal/public playlist and album resolution, shuffle/repeat, Liked Songs, Telegram polling/message authorization, HTTP 403 diagnostics and SQLite history/migration tests (mock HTTP responses and temporary local databases):

    dotnet run --project src/tests/BadWolfAudioBot.SpotifyTests -c Release

On Windows x64, also verify that all three native libraries actually load and export the required functions:

    dotnet build src/BadWolfAudioBot.sln -c Release
    dotnet run --project src/tests/BadWolfAudioBot.AudioTests -c Release -- --voice-native-dir src/BadWolfAudioBot/bin/Release/net8.0-windows/win-x64

The outgoing PCM stream is paced by a dedicated worker with monotonic 20 ms deadlines, a Windows high-resolution waitable timer (normal cancellable wait fallback), and best-effort MMCSS audio thread registration. The UDP transport drains in-flight sends before shutdown. Manual Windows smoke tests: verify application isolation, device audio, silence, volume, stopping, closing a source window, disconnecting the bot, unplugging a device and sustained audio playback.

End-to-end testing with a real bot and an authorized Spotify account is still required to verify live voice interoperability, nickname permissions, activity and playback commands. The automated tests use local or mocked services.

## Spotify tab

BadWolfAudioBot has three tabs in the same window: **Audio relay**, **Spotify** and **Telegram**. The Spotify tab provides personal playback controls through official Spotify OAuth PKCE and Web API commands and remembers its authorization locally. All tabs use the same light/dark theme. The application name, version, tabs, Start/Stop streaming controls and theme switch share a compact header; the streaming buttons wrap onto a second row at narrow window widths. The Spotify playback toolbar stays visible above its collapsible API settings. Switching tabs keeps the existing audio connection, source and Spotify session; the global Start/Stop controls remain available. The Spotify tab embeds the official Web Player in WebView2 for personal playback. The search field remains editable during background API calls and navigation; the Play button and Enter execute only when the controller is ready. The browser automatically fits its available width and height to keep the playback footer accessible. Use the minus/plus buttons for manual zoom and **Fit** to resume automatic sizing; at very small window sizes, collapse Spotify API settings for more player space. Its browser profile is persistent in `%LOCALAPPDATA%/BadWolfAudioBot/BrowserProfile/`. The player initializes at app startup, even when Audio relay is the selected tab. With saved API authorization, Connect devices refresh automatically at startup and after browser navigation or reload. The controller restores an unambiguous previously selected device if its ID changes and retries an explicitly rejected device command (HTTP 404) at most once on an updated matching ID. Device discovery does not start playback automatically. When the previously selected Connect device disappears, read-only discovery retries with capped backoff, preserves the preferred device and accepts only an exact ID or an unambiguous matching name/type. A renderer exit may trigger one WebView2 reload; missing devices alone never reload the player. During a live relay, an empty selected-device playback state prompts occasional device-list verification. During a live Discord relay, a separate read-only playback-state monitor checks the selected Spotify device approximately every eight seconds. Open the API settings to authorize search-and-play in the left column and select a Spotify Connect device in the right column. Microsoft Edge WebView2 Runtime is required; Spotify DRM compatibility in embedded browsers is not guaranteed. The window list includes BadWolfAudioBot and defaults to this instance's main window when no previous selection is available. Refresh preserves a manually selected source while it is still available; output-device selection is unchanged. Only capture and transmit audio you have permission to share. See [Spotify setup and controls](src/BadWolfAudioBot/Spotify/README.md).

## Independent local and Discord volume

For authorized audio, use a dedicated virtual playback endpoint (for example [VB-CABLE](https://vb-audio.com/Cable/), installed separately) if the local listening level must differ from the relay level. The application does not install a driver, change Windows default devices or modify another application's mixer settings.

1. In Windows Settings > System > Sound > Volume mixer, route only the desired source application to the virtual playback endpoint (for VB-CABLE, **CABLE Input**). Keep its mixer volume and the capture endpoint's volume at the intended source level. Leave Discord and other applications on the normal physical output.
2. In BadWolfAudioBot choose **Output device**, refresh, and select that virtual playback endpoint, not the cable's recording endpoint.
3. Enable **Local monitoring**, select your headphones/speakers as **Local output device**, and set **Local volume** and **Stream volume** independently. Disable any separate Windows “Listen to this device” routing for the cable.
4. Start streaming. The captured PCM feeds two bounded queues: one for Discord, one for the local WASAPI render endpoint. Either volume may be 0%; changing one never changes the other. Local monitoring is active only during streaming and does not alter Windows mixer settings. At 0% the local stream renders silence.

The source and local output must be distinct; same-endpoint monitoring is rejected to prevent a direct feedback loop. Only endpoint capture supports the optional monitor; ordinary application/window capture is unchanged. If the local output fails, Discord relay continues and a local warning is shown. Both gains, endpoint IDs, source mode and monitoring preference are remembered on normal close. Missing saved endpoints require explicit selection; no silent fallback to a different device. The device-level capture warning still applies: only route audio you have permission to share to the dedicated cable.

## Telegram: save tracks to Liked Songs

The optional Telegram integration uses the same authorized Spotify API account as the Spotify tab. It is independent of Discord and does not play, pause, queue or transmit a track.

1. In Telegram, open [@BotFather](https://t.me/BotFather), create a bot with /newbot and copy its token. Keep the token private.
2. In BadWolfAudioBot's **Spotify** tab, authorize the account whose Liked Songs you want to manage. If already authorized with an earlier version, choose **Forget account** and then **Connect Spotify** to grant **user-library-read** and **user-library-modify**. Web Player login and API authorization are independent.
3. In the **Telegram** tab, enter the token and leave the authorized user IDs empty. Press **Start and save**. Open a private chat with your bot and send /start; it replies with your numeric Telegram user ID. Empty allowlist means discovery only: nobody can save tracks.
4. Press **Stop**, enter your ID (or multiple trusted IDs separated by commas or spaces), then press **Start and save**. Only allow users you trust to modify the connected account's library.
5. Share a Spotify track into the private bot chat, or paste its direct https://open.spotify.com/track/... link (localized links, share query parameters and spotify:track: URIs are accepted). Send one distinct track per message; albums, playlists and shortened links are not supported. The bot responds with the artist, title and either Added to Liked Songs, Already in Liked Songs, or an actionable error.

The application must be running, but no Discord connection, active stream or selected Spotify Connect device is required. The bot uses Telegram long polling over HTTPS, and only private messages from explicitly allowed numeric IDs may modify the library. Unauthorized senders can use /start to see their own ID but cannot save tracks. The current Spotify account is the target, not a Discord user's named playlist. The bot checks the official library membership endpoint before saving; repeated submissions do not add another copy. Pending Telegram messages may be delivered when the application restarts. Stop disables automatic startup and cancels polling; a save already accepted by Spotify cannot be undone by cancellation. If a response is lost, resend the link to check membership. **Forget token** removes the local encrypted Telegram credential when stopped; revoke it through BotFather if compromised. The token is protected by Windows DPAPI in the existing settings file; the enabled state and user IDs are remembered. No message contents or credentials are written to the diagnostic log. Only one polling instance may use a token; disable other instances and any existing webhook.

## Discord playback commands

Enable **Allow playback, playlist and volume commands from Discord** in the Audio relay tab after connecting the bot. Commands are registered in the selected server; the Discord installation must include the `applications.commands` scope (the ordinary bot installation normally includes it). If registration fails, check the bot installation and refresh the server list. No Message Content Intent is required.

| Command | Action |
| --- | --- |
| `/play` | Resume the current Spotify playback context |
| `/play song:Artist - Title` | Search for and request the first matching track |
| `/play song:https://open.spotify.com/track/<id>` | Request the exact linked track; Spotify track URIs also accepted |
| `/playlist` | Start the caller's personal playlist |
| `/playlist user:@nickname` | Start another Discord member's personal playlist |
| `/playlist name:Rock Mix` | Find and start a Spotify playlist or album by name |
| `/playlist name:Pink Floyd - The Wall` | Find an album using its artist and title |
| `/playlist name:album: The Wall` | Search only albums, even if a playlist has the same name |
| `/playlist name:Liked Songs` | Start the connected Spotify account's saved tracks, without creating a playlist |
| `/playlist name:https://open.spotify.com/playlist/<id>` | Start an exact playlist link or Spotify playlist URI |
| `/playlist name:https://open.spotify.com/album/<id>` | Start an exact album link or Spotify album URI |
| `/like` | Add the current track to the caller's named playlist on the authorized Spotify account, creating it if needed |
| `/unlike` | Remove the current track from the caller's playlist; never create a playlist |
| `/nowplaying` | Show the selected device's current Spotify track, playing/paused state and elapsed/total time; show current shuffle and repeat |
| `/shuffle` | Toggle shuffle using the selected device's actual state |
| `/shuffle state:on/off/status` | Set shuffle explicitly or read its current state |
| `/repeat` | Cycle repeat: off → playlist/album → track → off |
| `/repeat mode:off/context/track/status` | Select repeat mode explicitly or read its current state |
| `/pause` | Pause playback |
| `/next` | Next track |
| `/prev` | Previous track |
| `/volume level:35` | Set stream volume to 35% (0–100) |
| `/volume` | Show current stream volume |
| `/volumeup` | Increase stream volume by 10 percentage points |
| `/volumedown` | Decrease stream volume by 10 percentage points |

The desktop app must be running and streaming; Spotify playback commands also require Spotify authorization and a Connect device selected. Volume commands use the live relay slider, do not require Spotify authorization and never change local monitoring volume. Only members of the selected server who are in the bot's current live voice channel may control playback. Permission is off for new installations and is remembered after explicit opt-in; it can be revoked while streaming. This permission includes managing participants' named playlists on the controller account and recording authorized play requests locally, so enable it only for trusted participants and inform them of the recording. Server/channel IDs are saved and restored on bot connection; unavailable saved selections are not replaced with another server or channel. Forgetting the bot token clears saved Discord selections and chat permission. Connecting the bot and starting a stream still require explicit user actions. The commands reuse the desktop playback controller, including device-ID recovery; they do not start a relay, join another channel, change the selected audio source or bypass media protections. Responses are private to the invoker. The optional song argument on `/play` distinguishes a new track request from resuming the current playback context. Only use playback and audio sharing where authorized. Existing Spotify authorizations need renewed consent for `playlist-read-private`, `playlist-modify-private` and `playlist-modify-public`: Forget account, then Connect Spotify with the same Client ID and account. The `/like` and `/unlike` commands read actual playback state and verify the selected device. Neither writes to Liked Songs. Track links use the official track API and exact URI, not a search; album/playlist, shortened and unrelated links are rejected by `/play`. Use `/playlist name:` for playlist or album links. The reserved name `Liked Songs` (case-insensitive) reads all saved-track pages with `user-library-read`, skips local and explicitly unplayable tracks, and requests playback of the ordered distinct track URIs on the selected device. It is not a native playlist context; Spotify controls queue/shuffle behavior and may impose playback request size limits. No playlist is created and no saved tracks are changed. A playlist actually named Liked Songs can still be selected by its exact playlist link. Anyone authorized to use Discord playback commands can request the controller account's Liked Songs. The desktop search field accepts the same direct links.

During a live relay, the bot automatically uses `Artist — Track` as its server nickname (up to 32 characters) and sets a standard Discord Listening activity (global to the bot). Grant the bot **Change Nickname** in the selected server; missing permission does not prevent streaming, activity or `/nowplaying`. The display follows the authorized, explicitly selected Spotify Connect device, not audio recognition; an unrelated device is never published. A paused track is marked in the activity. Metadata is checked approximately every eight seconds, with backoff on Spotify errors/rate limits; nickname and activity writes occur only when the displayed value changes. `/nowplaying` gives a private, fresh playback snapshot with a text progress bar and elapsed/total time when available, not a live-updating Discord Rich Presence bar. On no current track or stream end the original nickname is restored (including no nickname) and the activity cleared. Cleanup is best effort if Discord is unreachable or permission is revoked; failed restoration is retried before another stream or disconnect. A forced process termination cannot guarantee nickname restoration. Metadata failures do not interrupt the audio relay. Track names in the nickname and activity are visible to other Discord users while streaming.

### Playback message controls

Successful `/prev`, `/next`, `/play` (with or without a song) and `/pause` responses (including the matching context-menu actions) contain two button rows: **Prev**, **Next**, **Play**, **Pause** and **Like**, **Unlike**. Like and Unlike add or remove the currently playing track from the clicking Discord member's personal Spotify playlist, using the same logic and permissions as the slash commands. They do not change playback. Play resumes the current Spotify context rather than searching for a new track; Pause pauses playback without disconnecting the bot. The retired `/stop` and `/resume` slash commands are removed from the selected guild during command registration. Use `/play` without arguments instead of `/resume`. Each click updates the same private Discord message and renews its buttons. A message revision can be used once to avoid duplicate skips, and the next revision is valid for 30 minutes. Only its requester can use it, in the active voice channel and original streaming/Spotify/device session. If the controls expire, the session changes or access is revoked, invoke a playback command again. Existing playlist-choice buttons and Spotify previews are unchanged.

### Discord context menu

In Discord, right-click the bot and use **Apps → Play / Resume**, **Pause**, **Next**, **Previous**, **Toggle Shuffle**, **Cycle Repeat**, or **Playback status**, wherever the client exposes user context commands. These guild-scoped commands reuse the same authorization and active voice-channel checks as the slash commands. Discord registers user context actions for users generally; invoking them on another member or bot is rejected. Play / Resume resumes the current Spotify context, rather than searching for a new song. Pause does not stop the Discord relay; Previous and Next behave like the Spotify player controls. Menu labels are static and cannot show checkboxes or current Spotify state. **Playback status**, `/nowplaying`, `/shuffle state:status`, and `/repeat mode:status` show a fresh Spotify snapshot privately. If the Discord client does not expose Apps on the bot in the voice view, use slash commands instead. The mode commands read the selected active device before writing, avoid redundant writes, and read back once after Spotify accepts the change. If Spotify has not yet confirmed the change, the response explicitly says so. They never infer an unknown state or switch to another active device. No additional OAuth permissions are needed.

## Personal playlists and play request history

Each Discord user gets a separate playlist on the desktop controller's authorized Spotify account. On the first `/like`, the bot uses the caller's Discord server display name as the playlist name. It reuses a uniquely named, unclaimed playlist owned by the account, or creates a private one if none is suitable. The local database binds the playlist ID to the immutable Discord user ID and Spotify account ID; later nickname changes do not switch the playlist, and equal display names do not share a bound playlist. Newly created private playlists also include a Discord user ID marker in their description to recover the binding after a local database loss. The bot never edits another user's already bound or marked playlist, or a followed playlist owned by another Spotify account. If several unclaimed playlists share the same name, `/like` creates a separate private list and `/unlike` refuses to guess. A mapped playlist keeps its existing Spotify name. Avoid exposing the marker by making a generated playlist public.

`/like` adds the current catalog track only when it is absent; `/unlike` removes the current track by URI only when it is present. It never creates or deletes a playlist. Existing Liked Songs remain unchanged. The playlist belongs to the controller's Spotify account, not to the Discord member's own Spotify account. Both commands honor the active voice-channel permission and current selected Connect device.

Use `/playlist` without arguments for your own list, `user:@nickname` to select another server member through Discord's native user picker, or `name:` for a Spotify playlist or album. Specify only one option. Personal playback uses the same account-scoped user ID binding/marker and unique unclaimed name rules as `/like`; it never creates or modifies a playlist. The mentioned member need not be in the voice channel, but the caller must be. Name search first checks all owned and followed playlists in the authorized Spotify library for a case-insensitive exact match. Otherwise, a combined public catalog search requests up to ten results of each type (playlist and album). Exact matches take priority over partial names; if more than one eligible result remains, the bot returns up to five numbered choices with type, playlist owner or album artist and release year (when available), original Spotify links and native Discord previews. Use `album: Title` to restrict the search to albums, or `album: Artist - Title` to narrow by artist. `Artist - Title` also works in a combined search. Use the matching **Play #1** through **Play #5** button or **Cancel**; links remain available for manual selection. Buttons are private to the original requester, expire after five minutes, and may be used once. Playback rechecks the live voice-channel permission, original voice session, Spotify authorization and device; if any changed, run `/playlist` again. The selected Spotify playlist or album ID is used directly without another catalog or metadata lookup. Discord controls the size of its native previews; the bot does not crop them or attempt to enumerate inaccessible public playlist items. Direct `https://open.spotify.com/playlist/<id>` and `https://open.spotify.com/album/<id>` links, including localized URLs and share parameters, and `spotify:playlist:<id>` and `spotify:album:<id>` URIs are supported. Spotify starts the full playlist or album context from position zero on the selected Connect device; its existing shuffle/repeat settings still apply. The bot does not fetch another account's playlist items or enqueue them individually. Missing, empty or inaccessible playlists or albums produce an error or not-found response. Public catalog availability depends on Spotify's API access and market; no additional OAuth scopes beyond the existing playlist permissions are needed. HTTP 403 errors identify whether Spotify denied library lookup, catalog search, playlist metadata or playback, and report a known missing scope or supported restriction reason when available. If library lookup is denied, use Forget account → Connect Spotify and grant the requested scopes; explicit Connect requests the consent dialog again. A forbidden request is not retried using a different playlist or device. For content restricted by Spotify, direct links may also be unavailable; the controller does not bypass API access restrictions.

The database is created on first use at `%LOCALAPPDATA%/BadWolfAudioBot/music.db` (SQLite via Microsoft.Data.Sqlite). Tables:

- `play_requests`: Discord interaction, server, voice channel and user IDs; username and display-name snapshots; original search, link or Discord user mention; UTC request/completion times; `request_kind` (`track` or `playlist`); resolved track URI, title and artists or resolved `playlist_uri` and `playlist_name` (these existing columns also store album context URIs and names); outcome (`pending`, `accepted`, `not_found`, `rejected`, `failed`, `cancelled`). Accepted means Spotify accepted the playback request, not proof the audio was heard. Requests that never received a completion remain pending. Only valid, authorized Discord `/play` requests with a song and `/playlist` commands are recorded; resume-only `/play`, desktop playback, auto-advance and unauthorized requests are excluded. Playlist launches are recorded as one request, not as individual tracks. An ambiguous search is recorded as rejected (no playback was submitted); selecting a button records the chosen playlist or album in a separate request. Existing databases migrate in place; old history and playlist bindings are retained.
- `playlist_bindings`: Spotify account ID, Discord user ID and Spotify playlist ID. Bindings prevent name collisions across users and accounts.

For example, inspect the history using a SQLite browser or query:

```sql
SELECT requested_at_utc, display_name, request_kind, query, track_name, artists, playlist_name, status
FROM play_requests
ORDER BY requested_at_utc DESC;
```

The database is local, unencrypted, retained across restarts and contains personal identifiers and search history, but no OAuth tokens, bot tokens or audio. Do not share it. A history write failure produces a warning but does not stop playback; playlist commands fail safely if the binding database is unavailable. Back up the database while the app is closed to preserve history and bindings. No history viewer or remote database service is included.

## Application icon

The original wolf-and-headphones artwork is kept as [SVG](src/BadWolfAudioBot/Assets/BadWolfAudioBot.svg). The matching [ICO](src/BadWolfAudioBot/Assets/BadWolfAudioBot.ico) contains 16, 24, 32, 48, 64, 128 and 256 pixel variants for Windows Explorer, taskbar, Alt+Tab and WPF window chrome. It is embedded in the application executable and WPF resources at build time; no external icon file is required at runtime. This does not change the Discord bot's avatar.

## References

- [Microsoft application loopback sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/ApplicationLoopback)
- [NAudio](https://github.com/naudio/NAudio)
