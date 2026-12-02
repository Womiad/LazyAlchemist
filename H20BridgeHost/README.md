# H20 PC bridge

The desktop Unity player listens for local bridge packets on `127.0.0.1:43829`. Start the packaged service on that same PC before connecting the phones:

Double-click [`Builds/H20BridgeHost-Window/H20BridgeHost.exe`](../Builds/H20BridgeHost-Window/H20BridgeHost.exe). It opens a separate status and settings window beside Unity; it is a self-contained Windows x64 single-file executable and does not require a separately installed .NET runtime. Keep this window open while using the physiology feature.

The window shows the PC's private Wi-Fi IPv4 address and SHA-256 certificate pin, plus the A/B connection, signal, clock, and Unity synchrony status. Use its buttons to start or stop capture and choose whether the synchrony skill reward is enabled. These controls do not draw over or replace the game HUD. Enter the displayed IP, pin, pairing code `LAZY-H20`, and a unique slot (A or B) in each phone app. If Windows Firewall asks, allow the bridge on the private network. Do not delete or replace the PFX beside the executable while phones are paired to its pin. Keep the PC and phones on the same trusted LAN.

The service accepts at most one phone per participant slot. It maps phone elapsed-realtime timestamps to the PC monotonic clock with periodic ping/pong measurements, rejects clock quality above 500 ms in Unity, and forwards RR intervals and connection/quality state to Unity over loopback UDP. A second loopback channel sends Unity state to the separate window and sends its controls back to Unity. The service does not persist physiological samples.

## Phone app

Open `H20PhoneBridge` with Android Studio and build the `app` debug APK. The Polar SDK dependency is fetched from JitPack, so the first Gradle sync needs internet access. Android 13 (API 33) or newer is required by Polar BLE SDK 8.3.0. On each phone, grant Nearby devices permission, enter that participant's H10 ID, and connect. This app supports one H10 per phone.
