# Phoenix

An open-source screen caster for Android. See and control your phones from a Windows computer over Wi-Fi, without a cable or typed commands.

- Pair by scanning a QR code or typing a 6-digit code. You do it once for each phone.
- Finds paired phones again by itself, even when their address changes.
- Add, rename and remove as many phones as you like, and use them side by side in one window. You can also open each screen in its own window.
- Control all phones together: clicks, swipes and typing on one phone are repeated on the others, scaled to each screen. A pause button lets you fix one phone on its own.
- Warns you when the phones stop matching: it pauses shared control and names the phone to check. It compares the open app, the page layout and the text in the box you're typing in. It doesn't compare other text on the page, or pictures.
- Three picture settings, from least delay to sharpest.
- Material 3 Expressive design, with light and dark themes.

## Requirements

- Windows 10 or 11 (64-bit), with Microsoft Edge, Google Chrome, Brave, Vivaldi or Firefox. Phone screens show inside the window when the browser can play H.264 video through WebCodecs. Otherwise they open in their own windows.
- Android 11 or newer, on the same Wi-Fi network as the computer

## Build

No developer tools are needed. In PowerShell, from this folder:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This creates `dist\Phoenix`. Open `Phoenix.exe` in that folder. The build downloads scrcpy from its official release and checks it against the published checksum.

## Add a phone

1. On the phone, open **Settings > About phone** and tap **Build number** 7 times. On Samsung it's under **Software information**.
2. In **Developer options**, turn on **Wireless debugging** and tap the words to open its page.
3. In Phoenix, click **Add a phone** and follow the steps.

If Windows asks about network access for adb, choose **Allow**.

## Privacy and safety

Phoenix talks only to your phones and to its own window on your computer. It has no accounts, ads or tracking. The names, serial numbers and last known addresses of your phones are kept in `%APPDATA%\Phoenix` on your computer.

To check that the phones match, Phoenix asks each one for a description of its current page, which includes the text on screen. The phone writes it to a temporary file, `/data/local/tmp/phoenix-page.xml`, which Phoenix reads and then deletes. Phoenix doesn't save the page text on your computer. The check runs only while you control all phones together.

Wireless debugging gives a paired computer full control of the phone. Use it only on Wi-Fi you trust, and turn it off when you don't need it.

## License

[Apache-2.0](LICENSE). Credits are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
