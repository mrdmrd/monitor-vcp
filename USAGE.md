# VcpSwitch

A small Windows tray app that switches your monitor's input source over DDC/CI
when you press a global hotkey. It uses only the Windows Monitor Configuration
API (`dxva2.dll`). It needs no admin rights, no installer and no other tools.

## Build

Requires the .NET 8 SDK or newer.

```powershell
dotnet publish -c Release -r win-x64 -p:PublishSingleFile=true --self-contained -o publish
```

This produces one file, `publish\VcpSwitch.exe`. Copy it anywhere and run it.
On first run it writes `config.json` next to the exe. Errors go to `log.txt`
in the same folder.

## Find the right input values

```powershell
.\VcpSwitch.exe --list | Out-String
```

Example output:

```
#0  "Generic PnP Monitor"  VCP 0x60 = no DDC/CI reply
#1  "Generic PnP Monitor"  VCP 0x60 = 17 (raw 0x0011)
```

The number after `VCP 0x60 =` is the input your monitor is showing now. To
find the values for your inputs, switch inputs with the monitor's own buttons
and run `--list` again after each switch. Common values from the MCCS standard
are 15 for DisplayPort 1, 16 for DisplayPort 2, 17 for USB-C Screen and 18 for HDMI 2,
but some monitors use their own numbers.

To try a value without starting the tray app:

```powershell
.\VcpSwitch.exe --set 18 | Out-String
```

`VcpSwitch.exe` is a windowed app. Piping its output (`| Out-String` in
PowerShell, `| more` in cmd) makes the shell wait for it to finish, so the
output does not end up after your prompt.

"No DDC/CI reply" usually means DDC/CI is turned off in the monitor's on-screen
menu, or the cable, dock or adapter does not pass it through.

## config.json

```json
{
  "MonitorMatch": "AOC",
  "VcpCode": "0x60",
  "Shortcuts": [
    { "Hotkey": "ScrollLock, ScrollLock", "Value": 17, "Label": "USB-C Screen" }
  ]
}
```

That is the default written on first run: one shortcut that switches to input 17
when you press Scroll Lock twice. The app never overwrites an existing
`config.json`. To get the defaults back, delete the file and restart the app.

- **MonitorMatch**: text to look for in the monitor description that `--list`
  shows. The match ignores case. Windows often reports every monitor as
  "Generic PnP Monitor". If nothing matches, the app uses the first monitor
  that answers a DDC/CI read of VCP 0x60 and writes a note to `log.txt`.
- **VcpCode**: the VCP code to write, in hex (`"0x60"`) or decimal (`"96"`).
- **Shortcuts**: add, remove or edit entries. Each entry needs:
  - `Hotkey`: modifiers and one key joined with `+`. The modifiers are `Ctrl`,
    `Alt`, `Shift` and `Win`. The key is a digit, a letter, `F1` to `F24`, or
    any other [WinForms `Keys`](https://learn.microsoft.com/dotnet/api/system.windows.forms.keys)
    name, such as `Home`, `PageUp` or `NumPad1`. Examples: `Ctrl+Alt+1`,
    `Win+Shift+F9`.
    Write the same key twice, separated by a comma, for a double press within
    half a second: `ScrollLock, ScrollLock`. A modifier-free key is fine here.
    Registering it takes the key over, so Scroll Lock no longer toggles its light.
  - `Value`: the value to write.

  If several shortcuts use the same hotkey, each press moves to the next one
  after the input the monitor is showing now. With two inputs that is a toggle,
  like a KVM switch:

  ```json
  "Shortcuts": [
    { "Hotkey": "ScrollLock, ScrollLock", "Value": 17, "Label": "USB-C Screen" },
    { "Hotkey": "ScrollLock, ScrollLock", "Value": 18, "Label": "HDMI 2" }
  ]
  ```
  - `Label`: the name shown in the menu and in the notification.

After you edit the file, choose **Reload config** from the tray menu. If
another app already uses a hotkey, the app says so in a notification and in
`log.txt`. The menu item for that shortcut still works.

## Tray menu

- One item for each shortcut
- **Show current input**: reads VCP 0x60. It shows only the low byte, because
  some monitors put junk in the high byte.
- **Open config**: opens the file in Notepad.
- **Reload config**
- **Start with Windows**: adds a `VcpSwitch` value under
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, or removes it.
- **Exit**
