# Android voice and video

- **Voice:** `AndroidVoiceAudioBackend` uses `AudioRecord` / `AudioTrack` at 16 kHz mono PCM16 (same as desktop).
- **Video:** `AndroidVideoFrameSource` captures JPEG from the front camera for P2P video.
- **Permissions:** `RECORD_AUDIO` and `CAMERA` are requested when the activity starts (`AndroidPermissionHelper`).

If capture fails, check system settings → app permissions for **Микрофон** and **Камера**.