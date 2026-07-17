# Webview ProcessBlocker

Windows tray program with a single purpose: monitor up to 5 programs you
choose and immediately terminate any WebView2 process
(`msedgewebview2.exe`) that any of them tries to open as a child — useful
for blocking unwanted WebView2-based popups/screens (e.g. embedded ads,
warnings, "update now" screens) without depending on the program itself
having an option to turn that off.

## How to use

1. Run `WebviewProcessBlocker.exe` **as Administrator** (needed to enumerate
   processes from other sessions/users and to be able to terminate them).
   The app manifest already requests elevation automatically — Windows will
   show the UAC prompt. (Don't have the `.exe` yet? See "How to build" or
   "Building the installer (MSI)" below.)
2. In the "Programs to monitor" list, add up to 5 programs: click
   **Browse...** and select the `.exe` (e.g. `acad.exe`), or type the name
   and click **Add**.
3. Every program you add starts with its checkbox already checked
   (enabled). Uncheck an item to pause it without losing it from the list,
   or select it and click **Remove selected** to remove it for good and
   free up a slot for another one (limit of 5 at a time).
4. Click **Start monitoring**.
5. Leave it running. If you check "Minimize to tray on close", the program
   keeps running hidden near the Windows clock.

The log at the bottom shows every time a process was blocked, and a
notification balloon also shows up in the tray. With the window minimized,
right-click the tray icon to turn monitoring on/off without needing to
restore the window.

### Running automatically with Windows (optional)

Check the **"Start with Windows (already monitoring)"** box in the main
window. This creates a Windows Scheduled Task (via `schtasks.exe`, task
name `WebviewProcessBlocker`) configured to run at logon with the highest
privilege level — unlike a manual shortcut in the startup folder, this task
**doesn't prompt UAC again on every boot**, because elevation was already
authorized the moment you checked the box (with the program already running
as Admin).

With the box checked, the program starts up automatically:

- **Hidden** (just the tray icon, without opening the window);
- **Already monitoring**, using the saved programs and their checked
  state — including immediately killing any WebView2 that's already
  running at that moment.

To turn off automatic startup, just uncheck the box (it removes the
scheduled task). The checkbox state directly reflects whether the task
exists or not — no need to configure anything manually in Task Scheduler.

If you were already using an earlier version of the app (before it became
"Webview ProcessBlocker") and had this option checked, you don't need to do
anything: the old task (`ProcessBlocker`) is cleaned up automatically the
first time the new app opens.

## Project structure

```
├── MainForm.cs, ProcessMonitor.cs, Program.cs   # app source code
├── app.manifest                                 # requires admin (requireAdministrator)
├── WebviewProcessBlocker.csproj                 # app project (net10.0-windows, WinForms)
├── WebviewProcessBlocker.ico                     # icon (window, tray, installer)
├── WebviewProcessBlocker.slnx                    # solution combining app + installer
├── Installer/                                   # MSI installer (WiX Toolset v6)
│   ├── Package.wxs
│   └── WebviewProcessBlocker.Installer.wixproj
└── assets/                                      # source art (not used in the build)
    └── icon1024.png                             # 1024×1024 PNG used to generate the .ico
```

`bin/`, `obj/` (root and inside `Installer/`) are build output, recreated
automatically by `dotnet build`/`dotnet publish` — not part of the source
code, and listed in `.gitignore`.

## How it works

It runs a fast scan (`CreateToolhelp32Snapshot`, every 150ms) of every
process on the system. On each scan, the program checks:

1. Is the process WebView2 (`msedgewebview2.exe`)? This is fixed — no
   longer configurable, since the app is exclusively focused on this.
2. Is its **parent** process one of the programs you checked in the
   monitored list?

If both conditions are true, it kills the child process immediately
(`Process.Kill()` — kills at the operating system level, so it works even
against windows with no working close button or that steal focus).

Besides the continuous scan, as soon as you click **Start monitoring**, the
program immediately runs a scan of processes that are **already running at
that moment** — so if the webview was already open and stuck before you
turned monitoring on, it's terminated right away, without waiting for the
process to be recreated.

### Important limitations

- There's still a small time window (in practice, up to ~150ms, the
  interval between scans) between the child process starting and the
  program being able to detect and terminate it. For "helper" processes
  like WebView2 this is usually enough, but it's not a 100% foolproof
  guarantee — there's no way to block the creation of a specific process
  (and not others) without a kernel driver, which is beyond the scope of a
  simple program like this one.
- In theory (a residual risk, not something observed in practice) there
  could be PID reuse between reading the scan and the termination call —
  the program checks whether the live process name still matches what was
  seen in the scan before killing it, to reduce this risk.
- Even running as Administrator, some protected processes (Protected
  Process Light, some antivirus/EDR components) may reject termination —
  in that case `[ERROR] Couldn't terminate...` shows up in the log. Regular
  WebView2 doesn't usually have this kind of protection.
- The program doesn't depend on the WMI service (`Winmgmt`) — the check is
  done directly via the Windows API (kernel32), which is also lighter.

## Requirements to build

- [.NET 10 SDK](https://dotnet.microsoft.com/download) installed (or Visual
  Studio 2022 with the ".NET desktop development" workload).
- Windows (the project uses WinForms + Win32 APIs, so it only builds/runs
  on Windows).

## How to build

Open a terminal in the project folder and run:

```powershell
dotnet build WebviewProcessBlocker.csproj -c Release
```

The executable will end up at something like:
`bin\Release\net10.0-windows\WebviewProcessBlocker.exe`

### Generate a single .exe (easier to distribute/use)

```powershell
dotnet publish WebviewProcessBlocker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

The final `.exe` will end up at:
`bin\Release\net10.0-windows\win-x64\publish\WebviewProcessBlocker.exe`

## Configuration migration

If a configuration from an earlier version exists (`%AppData%\
ProcessBlocker\config.txt`, old "1 target + block list" format) and no new
configuration exists yet, the single monitored program you had configured
is automatically reused as the first (already enabled) entry of the new
list. The old block list is discarded, since that concept no longer
exists — the blocked process is now always WebView2. The old file isn't
deleted, just left alone.

## Building the installer (MSI)

There's a separate project, `Installer\WebviewProcessBlocker.Installer.wixproj`,
based on the [WiX Toolset](https://docs.firegiant.com/wix/) v6, that
packages the app into an `.msi` installer (installs into `Program Files\
WebviewProcessBlocker\`, creates a Start Menu shortcut, and registers an
entry in "Add or remove programs"). No need to install anything globally
besides the .NET SDK itself — the WiX packages are resolved via NuGet on
the first build.

Building the installer already triggers a self-contained `dotnet publish`
of the main app automatically first — just one command:

```powershell
dotnet build Installer\WebviewProcessBlocker.Installer.wixproj -c Release
```

The final `.msi` ends up at:
`Installer\bin\x64\Release\WebviewProcessBlockerSetup.msi`

Running that `.msi` will prompt for UAC (needed to install into Program
Files), and once installed, `WebviewProcessBlocker.exe` sits at a stable
path (`Program Files\WebviewProcessBlocker\WebviewProcessBlocker.exe`).
This matters because the **"Start with Windows"** checkbox in the app
registers the Scheduled Task pointing at the `.exe` path in use — installed
via MSI, that path doesn't change between updates, unlike running a loose
`.exe` copied manually.

If you already had the previous version (`ProcessBlocker`) installed via
MSI, running this new installer removes the old installation automatically
(same product, in-place upgrade) and creates the new one at
`Program Files\WebviewProcessBlocker\`.

There's also a `WebviewProcessBlocker.slnx` at the root combining both
projects (main app and installer), useful for opening everything together
in Visual Studio. **Don't use `dotnet build`/`dotnet build -c Release`
without specifying the project** at the root — since that `.slnx` is the
only one there, the command ends up building the whole solution, and the
solution's platform mapping overrides the `Platform=x64` set inside the
`.wixproj`, making the installer fail (`ICE80`, 32-bit component in a
64-bit directory). Day to day, always build each project explicitly:
`dotnet build WebviewProcessBlocker.csproj -c Release` (app) or
`dotnet build Installer\WebviewProcessBlocker.Installer.wixproj -c Release`
(installer, which publishes the app on its own).

## License

The software is provided "as is," with no warranty, and use is entirely at
your own risk — full responsibility for how it's configured and used rests
with the user. The installer requires accepting these terms before
installing. Full text: [EULA.md](EULA.md).

## Credits

Built with [Claude Code](https://claude.com/claude-code).
