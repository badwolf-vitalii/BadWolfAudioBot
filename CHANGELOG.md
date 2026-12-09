# Changelog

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
