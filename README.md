# Claude Sessions

A panel for Windows that lists your Claude Code sessions and shows which ones are working and
which ones are waiting for you. It docks to the left or right edge of a monitor and other windows
make room for it, or it folds away to a thin strip.

![The panel, with sessions grouped by Needs you, Working, Open and Recent](docs/panel.png)

This is an unofficial tool. It is not made or endorsed by Anthropic.

## Install

1. Download `ClaudeSessions.exe` from the [latest release](https://github.com/mversion/claude-sessions-widget/releases/latest)
   and put it in a folder where it can stay. It is built for 64-bit Windows and tested on
   Windows 11; nothing else to install.
   The exe isn't signed, so Windows SmartScreen may warn the first time: More info > Run anyway.
2. Set up the hook below. **Without it the list stays empty.**
3. Run `ClaudeSessions.exe`. To start it with Windows, tick that in its settings.

### The hook

Claude Code can run a small script when something happens in a session. This one writes each
session's state to a file on your PC, and the app reads those files. It needs [Node.js](https://nodejs.org).

Save [`hook/session-hook.mjs`](hook/session-hook.mjs) somewhere permanent, then add this to
`%USERPROFILE%\.claude\settings.json`, with your own path in all eight places. If the file already
has a `hooks` section, add these to it.

```json
{
  "hooks": {
    "SessionStart":      [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "UserPromptSubmit":  [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "PreToolUse":        [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "PostToolUse":       [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "PermissionRequest": [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "Notification":      [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "Stop":              [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }],
    "SessionEnd":        [{ "hooks": [{ "type": "command", "command": "node \"C:/path/to/session-hook.mjs\"" }] }]
  }
}
```

Sessions show up from their next prompt onwards.

## Using it

- **Click a session** to open it in the Claude desktop app. For a session the desktop app doesn't
  know, it copies the `claude --resume` command instead.
- **Collapse it** with the arrow in the header. The strip shows a coloured dot and how many sessions
  need you or are working. Rest the mouse on it and the panel opens over your other windows; move
  off and it folds away. Click the arrow to keep it open.
- **Hide it** with the minus button. Click the icon by the clock to bring it back.
- **Search** all sessions with Ctrl+F.

Under **… > Settings** you can choose the side, the monitor and the width of the strip, which
sections to show and in what order, and how far back Recent goes. Turn docking off to use it as a
floating window.

## What it reads and writes

Everything stays on your PC; the app makes no network connections.

- `%USERPROFILE%\.claude\streamdeck-sessions`: the session states written by the hook, including the
  first 60 characters of a session's first prompt, used as a fallback title. Records of ended
  sessions are deleted after 60 days. The folder name comes from a Stream Deck plugin that uses the
  same files.
- `%LOCALAPPDATA%\Claude-Data`: the desktop app's own session records, for titles and links. Read only.
- `%USERPROFILE%\.claude\sessions-widget\settings.json`: the app's settings.

These session records and links aren't a documented interface, so a Claude update can break titles
or opening a session. It has been tested with one installation of the desktop app; if yours keeps
its data elsewhere, the list still works but clicking a session copies the command instead.

## Build

With the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none
```

## Licence

[MIT](LICENSE)
