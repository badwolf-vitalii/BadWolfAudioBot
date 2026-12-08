# Spotify tab

The Spotify tab in BadWolfAudioBot provides personal playback controls through the official Spotify Web API. There is one desktop window and one application executable. Spotify playback commands do not start or configure Discord audio capture.

## Setup

1. Open [Spotify Developer Dashboard](https://developer.spotify.com/dashboard) and create an application for Web API.
2. Register the exact redirect URI: http://127.0.0.1:8765/callback.
3. Ensure the application owner has Spotify Premium and your account is allowed to use the application.
4. Open src/BadWolfAudioBot.sln in Visual Studio 2022 and run BadWolfAudioBot. Select the **Spotify** tab.
5. Paste your application Client ID and click **Connect Spotify**. Authorize in the default browser. A Client Secret is not needed.
6. Open Spotify Web or the regular Spotify application and select your personal playback device. Click Refresh, select the device in the controller, type a song or artist and press Enter (or Play first result).

The controller requests the first track in the Spotify Web API search results (limit 1), then sends an ordinary playback command to the selected device. The result order may differ from Spotify's consumer search interface. It never substitutes a lower-ranked result automatically. Previous, Pause, Resume, Next, and Refresh are also available. Open Spotify Web opens the regular browser, not a WebView. Browser cookies are managed by that browser.

The Client ID and refresh authorization are remembered locally. Spotify may revoke or expire the refresh token, at which point authorization is required again. Spotify's development quota and rate limits apply. Both tabs share the application's saved theme. Changing tabs does not reset the audio relay or Spotify controller. The previous Spotify settings location is retained to preserve existing authorization. Playback is not started automatically at launch.

## Privacy and authorization

This is a local personal-use controller. It requests only user-read-playback-state and user-modify-playback-state scopes. Search queries, commands and authentication requests are sent directly to Spotify's official HTTPS endpoints. No external backend, telemetry, audio recording, Discord integration or cloud token storage is used. It stores the Client ID, theme and refresh token (encrypted using Windows DPAPI for the current Windows user) in %LOCALAPPDATA%/BadWolfSpotifyController/settings.json. Access tokens are held in memory. Track metadata and device lists are not persisted. The local OAuth callback listens only on IPv4 loopback, uses PKCE and validates the random OAuth state. The browser manages its own login session. Do not share the settings file.

Use **Forget account** to remove the locally stored authorization. To revoke Spotify access itself, visit [Spotify account apps](https://www.spotify.com/account/apps/). Spotify content is for authorized personal playback; the controller does not grant broadcasting or redistribution rights. See [Spotify Developer Policy](https://developer.spotify.com/policy) and [Spotify Privacy Policy](https://www.spotify.com/legal/privacy-policy/).

## Build and tests

From the repository root:

    dotnet build src/BadWolfAudioBot.sln -c Release
    dotnet run --project src/BadWolfAudioBot -c Release
    dotnet run --project src/tests/BadWolfAudioBot.SpotifyTests -c Release

The tests use fake HTTP responses and dummy credentials, not Spotify accounts. They verify PKCE, callback state validation, session refresh and rotation, search and playback requests, device filtering, quota errors and Windows DPAPI persistence. Live OAuth and actual playback require the user's Spotify application and Premium account.
