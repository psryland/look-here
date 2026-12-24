# Look Here

Point things out to people, or send a marked-up request to your Copilot session.

Look Here is a portable Windows tray app for screen-share calls. Run it, share the code it shows, and everyone in the session gets a named,
coloured pointer that the others can see on top of their screens. It is a way to communicate, not remote control: pointers never click, type or take focus.

AI agents can use it too, to show you where to click or where something is on your screen.

Website and download: https://look-here.rylogic.co.nz

## Using it

1. Run `LookHere.exe` (no install, no sign-in). A popup shows your code, e.g. `K7QM-4PZX`.
2. Paste the code into the call chat. The other person runs the app, pastes the code into **Join someone** and presses Enter.
3. **Hold Right Ctrl** and move the mouse to point. While held:
   - left click shows a ripple, left drag draws a laser trail, right click pulses, the wheel changes pointer size;
   - your clicks don't reach your own apps;
   - release the key or press Esc to stop.

The session window stays open when you switch apps. Drag its title bar to move it. **×** or **Esc** hides it in the tray; click the tray icon to bring it back. Use **Quit** to exit.

Right-click the tray icon and choose **Settings…**. Remote pointers appear on the monitor (or window) you choose under **What I'm sharing**. It should match what you share in the call.
The pointer you send is mapped onto the meeting window under your cursor, or onto a frame you draw with **Pointing frames**, so it lands in the same place on the other screen.

Optional: **Open join links with this app** registers `lookhere://` links for your user, so a shared join link opens the app directly.

**Start with Windows** in Settings is off by default. Enable it to start this copy in the tray at sign-in without opening the session window.
It applies only to your Windows account and does not enable Copilot notes. Turn it off before deleting the executable or re-enable it after moving it.

Updates: the app checks for a new release at startup and daily, and shows a notification when there is one. **Update to version X** (or **Check for updates…**)
in the tray menu downloads it, checks it is signed by Rylogic Limited, replaces the exe in place and restarts the app.
The tray menu shows the installed version. **Settings → Download latest release…** opens GitHub for manual downloads.

## Desktop notes for Copilot

Desktop notes require a separate Copilot extension that is not included in the public download. Remote pointing and the pointing MCP server work without it.
If you have the extension, use the default profile.
Install the executable as `%LOCALAPPDATA%\LookHere\LookHere.exe`. Right-click the tray icon and choose **Receiving AI Session** to select a running Copilot session.
The check mark shows the current recipient. Choose **None** to stop. Only sessions running the picker-aware extension appear; after a tray restart allow up to a minute for them to reconnect.
No remote room or pointing MCP setup is required.

Press **Pause** to freeze the monitor containing the foreground window. Hover over an icon for its name and shortcut.
To change the default, click **Settings → Copilot notes → Choose hotkey** and press a key, optionally with Ctrl, Alt or Shift.
Press **Esc**, click the button again or switch away to cancel. The shortcut is system-wide. If Windows rejects it, the previous shortcut stays active.
Use **Select (1)** to drag a mark, a comment box or its anchor independently. Choose Comment, Highlight, Arrow, Pen or Rectangle with **2–6**.
Drag any comment edge or corner to resize it. Switch out of Select to edit comment text.
Use the Undo and Redo icons or **Ctrl+Z** and **Ctrl+Y** (**Ctrl+Shift+Z** also redoes) outside text editing.
**Esc** leaves text editing or cancels. The **×** after Send cancels without submitting; confirm cancellation when prompted.
**Ctrl+Enter** submits; **Ctrl+Shift+Enter** sends just the notes and context initially.

The app saves the full screen locally only on submission. Copilot receives typed text and coordinates separately from an optional clean,
scaled crop. It can request further crops during that attachment. Check for private material before submitting. Copilot's own data policies
apply to sent content. The pointer relay and peers never receive notes. To clear local history use **Delete saved notes now** in Settings.

## AI agents

`LookHere.exe mcp` is an MCP server (stdio) that glides an agent pointer, prompts clicks, and draws circles, highlights and arrows on the local screen:

```json
{ "mcpServers": { "look-here": { "type": "local", "command": "C:\\Users\\<user>\\AppData\\Local\\LookHere\\LookHere.exe", "args": ["mcp"], "tools": ["*"] } } }
```

The server's built-in instructions tell agents how to use the tools and how to convert screenshot positions into physical screen pixels.

`LookHere.exe mcp --join CODE --name "My agent"` joins a session as a remote member instead, so an agent on another machine can point on your screen.

## How it works

Every instance keeps one outbound WebSocket (TLS, port 443) to a small relay in Azure, so it works behind NAT, proxies and firewalls.
A code is a room id plus a secret; the relay checks it with an HMAC verifier and locks a room after repeated wrong guesses.
Pointer positions are 12-byte frames, expressed as fractions of the receiver's shared area, so screen sizes and DPI don't matter.
Where the network allows, pointer frames take an encrypted direct UDP path between members for lower latency; the relay remains the fallback.

See [docs/design.md](docs/design.md) for the full design.

## Repository

| Path | Contents |
|---|---|
| `src/LookHere.Core` | Protocol, session codes, relay client (platform-neutral) |
| `src/LookHere.Relay` | WebSocket relay (ASP.NET Core) |
| `src/LookHere.Windows` | Tray app and MCP server (NativeAOT, Win32) |
| `tests/LookHere.Tests` | Unit and end-to-end tests |
| `infra/` | Azure Bicep and deployment script |
| `web/` | Landing and join pages (Static Web App) |

## Building

Requires the .NET 10 SDK.

```powershell
dotnet build LookHere.slnx
dotnet test LookHere.slnx

# Portable exe (about 6 MB, no runtime needed)
dotnet publish src/LookHere.Windows -c Release -r win-x64 -o artifacts/publish
```

### Local testing

```powershell
# Run a relay on http://localhost:5199
dotnet run --project src/LookHere.Relay --urls http://localhost:5199

# Debug builds can use it; --profile lets two instances run side by side
$env:LH_RELAY_URL = "ws://localhost:5199/v1"
.\src\LookHere.Windows\bin\Debug\net10.0-windows\LookHere.exe --profile A
.\src\LookHere.Windows\bin\Debug\net10.0-windows\LookHere.exe --profile B --join CODE
```

### Deployment (one-time)

```powershell
./infra/deploy.ps1 -Subscription <name or id> -ResourceGroup rg-one-blind-mouse -CustomDomain look-here.rylogic.co.nz
```

`-CustomDomain` is optional and needs a CNAME record pointing at the site's `*.azurestaticapps.net` host name first.
Then put the printed relay URL and site address into `src/LookHere.Windows/AppConfig.cs`, and set the download link in `web/js/config.js`.
