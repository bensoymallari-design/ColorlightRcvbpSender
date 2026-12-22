# 5A-75E parameter sender

Avalonia desktop app for opening a Colorlight `.rcvbp` file and sending it to a **5A-75E** receiving card. It uses the same .NET 10 and Avalonia 12 layout as the other Colorlight desktop apps.

The receiving card does not take the `.rcvbp` file as raw bytes. Colorlight software compiles the file into parameter packs. This app does that through one of the official local interfaces:

- A Colorlight player (A-series, C-series, and similar) on the LAN
- CLTPlatform, when a sender or processor is connected and CLTPlatform is running on port 8086

A direct gigabit cable from this computer to the 5A-75E can detect the card and read its firmware and cabinet size. Detection does not change the card.

## Run

.NET 10 SDK.

```sh
dotnet run --project src/ColorlightRcvbpSender/ColorlightRcvbpSender.csproj
```

## Windows build

```sh
dotnet publish src/ColorlightRcvbpSender/ColorlightRcvbpSender.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

The published program is `publish/win-x64/ColorlightRcvbpSender.exe`.

Direct-cable detection on Windows needs [Npcap](https://npcap.com) with WinPcap API-compatible mode, and the app should be started as Administrator. On Linux, start the app with `sudo`.

## Use

1. Open the `.rcvbp` or `.rcvp` file. The window shows module size, scan, control area, chip id, and the records inside the file.
2. Choose how the 5A-75E is connected.
   - **Player:** enter the player address. Defaults are `192.168.42.129` on the USB debug cable, `169.254.32.1` on a direct Ethernet cable, and `192.168.43.1` on the player hotspot. User is `admin`. Firmware before 1.70.2 uses password `console`. Later firmware uses `Console@123`.
   - **CLTPlatform:** start CLTPlatform, then detect. The sender or processor must already see the receiving card.
   - **Direct cable:** choose the Ethernet interface. Detection is read-only.
3. **Send to card** applies the file until the card loses power.
4. **Save to receiver** writes flash. Type `SAVE` to confirm. Read the current file back first if you want a copy of the settings already on the card.

Close LEDVISION, PlayerMaster, and LedUpgrade before using the player connection. Those programs hold the same receiver link.

The practice sample in `fixtures/` is only for checking the file inspector. It is not a cabinet configuration.

## 5A-75E limits used by the file check

- Gigabit Ethernet, either RJ45 port
- Up to 32 parallel data groups
- Scan up to 1/128
- Control area up to 1024 × 256 for PWM chips, and 1024 × 128 for normal chips
- Supply 3.8–5.5 V

A file that opens cleanly still needs a visual check on one cabinet before it is saved to the rest of the screen.

## Tests

```sh
dotnet test ColorlightRcvbpSender.slnx
```
