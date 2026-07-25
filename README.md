# HearthLens

A privacy-first Windows app for local RTSP camera viewing, motion detection,
recording, and ONVIF PTZ control.

HearthLens is an early-stage, local-first desktop client for home IP cameras.
The current prototype connects directly to RTSP streams without a cloud
service and keeps camera credentials in process memory only.

## Current features

- Native Windows desktop UI built with WPF and .NET
- RTSP over TCP playback powered by LibVLCSharp
- Digest authentication
- Switching between multiple cameras exposed by one RTSP device
- Playback, buffering, error, and disconnect status
- No credentials stored in source code or committed configuration

## Roadmap

- Secure camera profiles using Windows credential storage
- Automatic reconnect and stream health monitoring
- Local snapshots and event recording
- Motion and person detection
- ONVIF discovery and PTZ controls
- Optional local face recognition

## Development

Requirements:

- Windows 10 or Windows 11
- .NET 10 SDK

```powershell
dotnet restore HearthLens.slnx
dotnet run --project .\src\HearthLens.App
```

Camera passwords must never be committed. Enter credentials in the app at
runtime.

## License

HearthLens is licensed under the MIT License.
