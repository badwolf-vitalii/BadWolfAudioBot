# BadWolfAudioBot

A Windows desktop application and Discord bot that streams real-time audio from selected playback devices or applications to Discord voice channels.

## Features

- Application / Window: capture the selected window's process and descendants, not an individual browser tab. Stops if the selected window closes.
- Output device: capture an active playback endpoint, including headphones and speakers. All audio on it can be shared, including notifications and calls; avoid feedback.
- Local WPF controls for bot connection, server, voice channel, audio source, start/stop, volume and audio level.
- 48 kHz stereo PCM with bounded buffering, silence on underrun and Opus transmission.
- No microphone, recording, virtual audio cable, FFmpeg or Spotify integration. Only share audio you have permission to transmit.

## Requirements

- Windows 11 x64 recommended; device mode can work on Windows 10, while process loopback requires Windows build 20348 or later.
- .NET 8 SDK / Visual Studio 2022 (17.8 or later, using an SDK supported by the installed Visual Studio version) with .NET desktop development.
- Discord.Net 3.20.2 and NAudio.Wasapi 2.2.1. Application capture uses the Windows ActivateAudioInterfaceAsync API directly.
- Compatible Windows x64 native Discord.Net voice dependencies (Opus, sodium and libdave, where not included in the NuGet packages). Obtain matching binaries from trusted upstream releases and place them in src/BadWolfAudioBot/native before building. Native DLLs are not bundled. See [Discord.Net releases](https://github.com/discord-net/Discord.Net/releases), [voice guide](https://docs.discordnet.dev/guides/voice/sending-voice) and [libdave](https://github.com/discord/libdave/releases).

## Setup

1. Create a bot in the [Discord Developer Portal](https://discord.com/developers/applications).
2. Install it to your server with View Channel, Connect and Speak permissions in the desired channel.
3. Open src/BadWolfAudioBot.sln in Visual Studio or run:

       dotnet build src/BadWolfAudioBot.sln -c Release
       dotnet run --project src/BadWolfAudioBot

4. Enter the bot token (or set DISCORD_BOT_TOKEN locally) and press Connect bot. Never commit or share the token. The app does not persist it.
5. Select the server, channel and audio source, then press Start streaming.
6. Press Stop streaming before switching sources. Closing the app stops capture and attempts to disconnect.

## Tests

Run the portable PCM buffer smoke tests:

    dotnet run --project src/tests/BadWolfAudioBot.AudioTests -c Release

Manual Windows smoke tests: verify application isolation, device audio, silence, volume, stopping, closing a source window, disconnecting the bot, unplugging a device and sustained audio playback.

The initial source prototype requires Windows end-to-end testing with a real bot and compatible native voice libraries. Compilation alone does not establish voice interoperability.

## References

- [Microsoft application loopback sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/ApplicationLoopback)
- [NAudio](https://github.com/naudio/NAudio)
