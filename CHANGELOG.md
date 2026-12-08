# Changelog

## 0.3.0

- Single .NET 8 WPF application with Audio relay and Spotify tabs, shared light/dark theme, compact header and custom multiresolution Windows application icon.
- Discord voice relay for selected output devices and application process trees, with bounded PCM buffering, Opus encoding and pinned DAVE-compatible native libraries.
- Persistent encrypted Discord token, theme and streaming volume; default selection of the current application window and retention of valid manual source choices.
- Embedded official Web Player with persistent browser profile; optional personal Spotify API search and playback controls, visible transport toolbar and saved encrypted OAuth authorization.
- Automatic Spotify Connect refresh at startup and after browser navigation, bounded registration follow-up and one device-command retry on a matching replacement after HTTP 404.
- Local WebView2 synthetic-tone diagnostics, account/device discovery logs and Windows, audio and API regression coverage.
- No automatic playback or streaming at launch; only transmit audio you have permission to share.
