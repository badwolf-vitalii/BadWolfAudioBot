# Spotify tab

Included in BadWolfAudioBot 0.3.0.

The Spotify tab in BadWolfAudioBot hosts the official Spotify Web Player in Microsoft Edge WebView2 and provides optional personal playback controls through the official Spotify Web API. There is one desktop window and one application executable. Spotify playback commands do not start or configure Discord audio capture.

## Setup

1. Open [Spotify Developer Dashboard](https://developer.spotify.com/dashboard) and create an application for Web API.
2. Register the exact redirect URI: http://127.0.0.1:8765/callback.
3. Ensure the application owner has Spotify Premium and your account is allowed to use the application.
4. Open src/BadWolfAudioBot.sln in Visual Studio 2022 and run BadWolfAudioBot. Select the **Spotify** tab.
5. Sign in to Spotify in the embedded Web Player. The browser profile is saved across restarts. Web Player compatibility depends on the installed WebView2 Runtime and Spotify's protected-media support.
6. For search-and-play via the API, expand **Spotify API settings**, paste your Client ID and click **Connect Spotify**. Authorize in the default browser. A Client Secret is not needed.
7. Start playback in the embedded player to make it available as a Spotify Connect device, then refresh the device list. If the embedded player appears, select it. Enter a song, artist or direct Spotify track link/URI and press Enter (or Play first result). You can also use Spotify's own controls directly in the embedded page.

For a text query the controller requests the first track in the Spotify Web API search results (limit 1), then sends an ordinary playback command to the selected device. Direct `https://open.spotify.com/track/<id>` links (including localized links and share query parameters) and `spotify:track:<id>` URIs resolve the exact track without search. Other URL types are rejected. The result order may differ from Spotify's consumer search interface. It never substitutes a lower-ranked result automatically. Previous, Pause, Resume and Next are always visible in the playback toolbar above the collapsible API settings, together with the track information. These controls are enabled after API authorization and device selection. Refresh is available in the settings. Home, Reload and ordinary browser page reloads invalidate cached Connect device IDs and automatically refresh the list after navigation. A previously selected device is restored by its current ID or an unambiguous matching name/type; ambiguous or unrelated devices are not silently substituted. Discovery allows one delayed follow-up when registration is slow, without periodic polling. A playback command explicitly rejected with HTTP 404 refreshes the devices and retries once only when a matching replacement ID is available. No retries on rate limits or network timeouts. Home and Reload navigate the embedded WebView2. WebView2 cookies and local storage are retained in `%LOCALAPPDATA%/BadWolfAudioBot/BrowserProfile/`. The web login is independent of API authorization; OAuth consent uses your regular browser. No media protection settings, user-agent overrides, or DRM workarounds are used.

The Client ID, refresh authorization and selected Spotify Connect device identity are remembered locally. At restart, the device is restored by its ID or an unambiguous name/type match. Forgetting authorization clears the remembered device. Spotify may revoke or expire the refresh token, at which point authorization is required again. Spotify's development quota and rate limits apply. Both tabs share the application's saved theme. At application startup the embedded Web Player initializes and the saved Spotify API session automatically refreshes its Connect devices, even while Audio relay remains the selected tab. Changing tabs does not reset the audio relay or Spotify controller or trigger another refresh merely because of a tab switch. The existing bounded follow-up covers delayed device registration. The previous Spotify settings location is retained to preserve existing authorization. Playback is not started automatically at launch.

## Privacy and authorization

This is a local personal-use controller. It requests user-read-playback-state and user-modify-playback-state for playback, and user-library-modify for the optional Discord /like command. Existing authorizations need to be renewed once via Forget account and Connect Spotify to grant the additional permission. The command saves the actual current catalog track on the selected Connect device to the authorized account's Liked Songs; it does not remove a saved track. Search queries, commands and authentication requests are sent directly to Spotify's official HTTPS endpoints. No external backend, telemetry, audio recording or cloud token storage is used. Optional [Discord playback commands](../../../README.md#discord-playback-commands) reuse the same local authorization and explicitly selected playback device. Discord receives command responses privately and the current selected device's track name/artist in the bot's nickname and standard activity during a live relay, never the Spotify token. `/nowplaying` shows an actual playback snapshot with elapsed and total time. It stores the Client ID, theme, preferred device ID/name/type and refresh token (encrypted using Windows DPAPI for the current Windows user) in %LOCALAPPDATA%/BadWolfSpotifyController/settings.json. Access tokens are held in memory. Track metadata and complete device lists are not persisted. The local OAuth callback listens only on IPv4 loopback, uses PKCE and validates the random OAuth state. WebView2 manages its own login session and browser data. Do not share the settings file or browser profile.

Use **Forget account** to remove the locally stored authorization. To revoke Spotify access itself, visit [Spotify account apps](https://www.spotify.com/account/apps/). Spotify content is for authorized personal playback; the controller does not grant broadcasting or redistribution rights. See [Spotify Developer Policy](https://developer.spotify.com/policy) and [Spotify Privacy Policy](https://www.spotify.com/legal/privacy-policy/).

## Account and device diagnostics

Spotify Connect devices belong to the authorized Spotify account, not to the shared Premium subscription. With two separate Duo accounts, sign in to the same intended account in the embedded player and the external OAuth browser. Forget account removes only the saved API authorization. To change the embedded player's account, use its own Log out and Log in controls. Use the Client ID registered for your intended app.

After connecting or refreshing, the API account display name appears in Spotify API settings when profile lookup succeeds. The account display name requires no additional OAuth scopes. For device-discovery troubleshooting, the local `%LOCALAPPDATA%/BadWolfAudioBot/Logs/voice.log` records HTTP status, token grant type, client ID suffix, reported requested scopes, returned device names and IDs, active/restricted flags, filtering decisions, selected device, current playback device, embedded browser audio status and API account display name. Device names/IDs and display names may identify your devices or account; review or redact those fields before sharing logs. Tokens, authorization headers, secrets, email addresses, search queries, raw HTTP bodies and audio are not logged. The existing bounded log rotation applies. Profile lookup uses one extra request per successfully verified session. Device discovery remains event-driven; during a live Discord relay only, the playback-state monitor checks the selected device approximately every eight seconds, pauses on rate limits, and stops when the relay ends.

## Embedded playback requirements

Install the [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) if it is missing. Spotify documents supported desktop browsers, not WebView2. A loaded page or a successful API response is not proof of working audio: verify actual track playback in the embedded view. The browser status indicates whether the document is producing audio. If Spotify rejects protected playback, the application reports the situation without attempting to bypass DRM. Sign-in persistence depends on Spotify's session validity.

## Build and tests

From the repository root:

    dotnet build src/BadWolfAudioBot.sln -c Release
    dotnet run --project src/BadWolfAudioBot -c Release
    dotnet run --project src/tests/BadWolfAudioBot.SpotifyTests -c Release

The tests use fake HTTP responses and dummy credentials, not Spotify accounts. They verify PKCE, callback state validation, session refresh and rotation, search and playback requests, device filtering, quota errors and Windows DPAPI persistence. Live OAuth and actual playback require the user's Spotify application and Premium account.
