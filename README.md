# Micro Launcher

Run a portable Node.js application on Windows from a renamed executable. Micro Launcher finds Node, starts your application, and lets you show, hide or stop its windows from the system tray.

## Quick start

1. Download [micro-launcher.exe](https://github.com/kucharskill/MicroLauncher/releases/latest/download/micro-launcher.exe) and save it as `demo.exe` in a writable application folder.
2. Place Node.js in a subfolder or make it available on PATH. The launcher requires .NET Framework 4.x.
3. Save this example as `demo_init.js` beside `demo.exe` and double-click the EXE.

```js
setTimeout(() => process.exit(0), 30000)
```

The launcher exits when the script finishes. Windows 11 24H2 and later support console-free startup. Earlier Windows versions may briefly show a console.

## Updates

At startup each copy checks GitHub Releases in the background at most once every ten minutes. The first launch starts the ten-minute interval. The launcher verifies the release asset against GitHub's SHA-256 digest and replaces only its own executable, preserving its filename. The next launch uses the new version. Each executable path has a separate timestamp and update lock under `%TEMP%\MicroLauncher`. Clearing that folder restarts the ten-minute interval. A failed check leaves the current version usable.

For a local build, put the following in `demo.json` beside `demo.exe`. Use an absolute path to a trusted Micro Launcher build. Each launch checks that file instead of GitHub. Remove the setting to resume GitHub checks.

```json
{"updatePath":"C:/build/micro-launcher.exe"}
```

## Launching an application

Copy the EXE to the application stack directory and rename it to match your application. For example, `demo.exe` searches for `demo_init.js` or a directory named `demo_init`.

1. The EXE directory is both the search root and Node's working directory, regardless of where the launcher was invoked.
2. Search starts at the root and visits subdirectories breadth first. Subdirectories are sorted alphabetically, ignoring case. Directory junctions and symbolic links are not traversed; inaccessible directories are skipped.
3. The first local `node.exe` takes precedence over Node from PATH.
4. Each searched directory is checked for `<appName>.js` first, then for the directory itself named `<appName>` or its immediate subdirectory with that name. The first match becomes `appPath`. An invalid application directory does not trigger a fallback to another candidate: Node reports the error.
5. If no local match is found, directories in the original PATH are checked in order. Empty and relative PATH entries are skipped.
6. Node receives `appName` and `appPath` as environment variables. PATH contains: Node directory; application directory; original PATH. For a file entry point, the application directory is the directory containing that file.
7. The resolved Node executable runs the resolved `appPath` using full paths. Additional EXE arguments are forwarded to the application. A directory may contain `package.json` with a `main` entry or `index.js`; Node resolves its entry point.

Environment changes affect only the launcher and its descendants. System and user PATH settings are unchanged.

When Node is found within the EXE's directory tree, the child environment also sets `NPM_CONFIG_PREFIX` to the Node directory, `NPM_CONFIG_USERCONFIG` to its `.npmrc`, and `NODE_PATH` to its `node_modules`. Global npm packages and their Windows command shims therefore stay within the portable Node directory, which remains first in PATH. `NPM_CONFIG_CACHE` points to `nodeLauncher/npm-cache` under the Windows temporary directory; the cache is disposable and is not required to run already installed packages. These paths are computed at launch, so moving the stack does not preserve an old absolute location.

When Node is resolved from the inherited PATH instead, those four variables are inherited unchanged. Its selected executable directory is still prepended to PATH. The launcher does not create or modify npm configuration files and does not install any global packages.

## Calling a package script

`app.exe --call <script> [-- <arguments>]` runs an npm script from the `package.json` in the resolved application directory. The launcher finds Node and prepares its environment as for an ordinary launch. This mode needs npm next to the selected Node installation and passes standard input, output, and error through to the caller. It returns the script's exit code. Each call can run independently of the tray instance and its lock.

## Application configuration and icon

Only after resolving `appPath`, the launcher determines the application directory: `appPath` itself for a directory entry point, or its parent directory for a JS file. It checks for `config.json` and `icon.ico` only in that directory. These files do not influence application discovery and are not searched for beside the EXE unless that is also the resolved application directory.

Configuration sections use the EXE name without its extension, with exact key matching. For `demo.exe`:

```json
{
  "demo": {
    "multipleInstances": true,
    "exitTimeout": 5000
  }
}
```

`multipleInstances` defaults to `false`. A missing configuration file, section, or property keeps the default. When disabled, another launch of the same EXE path in the current Windows session exits with code 0 without starting Node. Separate EXE paths have separate locks. Setting the property to `true` allows multiple instances. Arguments from a blocked launch are not forwarded to the existing instance.

`exitTimeout` defaults to 5000 milliseconds and must be an integer between 1 and 2147483647. It controls how long `Exit` and `Restart` wait for Node. Each explicit extension resets the same timeout.

Malformed JSON, a non-object root or selected section, a non-boolean `multipleInstances`, or an invalid `exitTimeout` produce an error dialog and exit code 1. Unrecognized settings are ignored. The configuration is read at startup only.

If `icon.ico` exists in the application directory, it overrides the EXE icon in the tray. An invalid or unreadable icon produces an error dialog and startup is aborted. Without that file, the EXE icon is used.

If no `appPath` is found, the launcher displays `Could not locate the application startup files.` Closing the dialog exits with code 1, without starting Node or adding a tray icon.

## Process supervision and tray

- Node starts without a console window, initially suspended. The launcher assigns it to a Windows Job Object before resuming it, which also covers ordinary Node descendants.
- The EXE stays in the tray until the main Node process exits. It then returns Node's exit code and terminates remaining processes in its job.
- Selecting `Exit` or `Restart` requests application exit over the control pipe and disables both actions. Additional requests are ignored. Node may perform application-specific cleanup and explicitly extend the timeout. If it exits, the launcher closes the remaining job processes and returns Node's exit code on `Exit`. If the timeout expires, the launcher closes the job, terminates Node and its descendants, and returns code 1 on `Exit`.
- `Restart` waits for cleanup or the timeout, stops remaining job processes and releases the instance lock. It then starts the executable at the same path with the original arguments. This also picks up an updated executable.
- Killing the launcher still closes the job immediately. This is forced termination, without a graceful application shutdown procedure.
- Hover over the tray icon to see the application name, unique process names and a summary such as `10 processes | 65 MB`. The list omits console helpers (`conhost`, `OpenConsole`, `cmd`, `powershell`, `pwsh`, `wscript` and `cscript`). The totals include every process in the job, including those helpers. Memory is the sum of their private working sets, rounded to the nearest MB (1,048,576 bytes). If Windows cannot report every private working set, the tooltip shows `N/A`. Long names are shortened to keep the totals within the 63-character limit.
- The icon is loaded from the application's `icon.ico`, falling back to the EXE icon. The default build uses the standard application icon.
- `Hide` hides visible top-level windows belonging to job processes. `Show` restores only remembered windows still belonging to those processes. Other processes' windows are excluded. Double-click toggles hiding and restoring. `Show` tries to bring one restored window to the foreground. It requests three taskbar flashes for the others and for the first window if Windows denies activation.
- The tray menu always starts with a non-clickable heading showing the EXE name without its extension. Each time the menu opens, `Hide` appears only if there are visible managed windows, and `Show` appears only if there are valid windows previously hidden by this launcher. Stale restore records and records for windows already shown elsewhere are discarded. Without either action, the window-action separator is omitted, leaving the heading, startup options, `Restart` and `Exit`.
- **Start with Windows** starts this copy at sign-in for the current Windows user. Each executable path has a separate Run entry. Uncheck it before moving or deleting the launcher.
- **Start minimized** hides managed windows in the tray on the next launch, including windows opened later until you select **Show**. A window may appear briefly before the launcher detects it. The setting is stored as **startMinimized** in the JSON file beside the executable (for example, demo.json). Unchecking it saves false and keeps the file and other settings.
- Both settings default to off. The CLI mode ignores them.
- For console windows, the launcher resolves the actual owning terminal window instead of hiding the ConPTY proxy (which would only minimize the terminal). The recorded console process must still belong to the job when the window is restored. This also allows Hide/Show when the terminal host itself runs outside the job. Hiding affects an entire window, not an individual terminal tab, including other tabs if they share that window.
- Unrelated windows, processes created by external services, and windows with no ownership link to a job process are not managed.
- Missing Node or application entry points and startup failures are shown in a message box. The launcher returns exit code 1 in these cases.

## Application control channel

Each launcher instance creates a private named pipe with a random name and access restricted to the current Windows user. Its full address is passed to Node in `NODE_LAUNCHER_PIPE`. The channel is optional: applications that do not connect continue to run normally; selecting `Exit` or `Restart` terminates their job after `exitTimeout`.

Messages are UTF-8 JSON objects delimited by a newline. Connect with Node's built-in `net` module. stdout and stderr are not part of this protocol.

To request a restart from Node, copy the updated [control helper](examples/control.js) into your app and call `await control.restart()` from a user action after installing your cleanup handler. The helper sends `{"type":"restart"}`. It resolves to `true` when it receives the shutdown request, or `false` if unavailable, already shutting down, disconnected or unanswered for five seconds. The replacement process starts after the current app exits or times out. Calling this unconditionally at startup creates a restart loop.

The launcher sends the same event once for both actions, even if the application connects after the click.

```json
{"type":"exitRequested"}
```

Application to launcher, resetting the deadline to the full configured `exitTimeout` from the time the message is received:

```json
{"type":"extendExitTimeout"}
```

Applications can register a process created by an external host, such as a terminal, before that process starts its own children:

```json
{"type":"registerProcess","pid":12345}
```

The launcher opens the process with SET_QUOTA and TERMINATE rights, assigns it to its Job Object, and replies with `{"type":"processRegistered","pid":12345,"success":true,"error":0}`. On failure, `success` is false and `error` contains the Windows error code. The application must wait for successful registration before starting descendants, since assignment does not retroactively enroll existing children. This enrollment preserves window discovery and forced termination even if a terminal host itself belongs to another process tree. Registration does not extend an exit deadline.

Extensions can repeat without a fixed limit. They are accepted only after shutdown was requested and before its current deadline expires. Unsolicited extensions do not initiate exit. Unknown or invalid messages and ordinary logs do not reset the deadline. Messages over 4096 bytes end the reader; pipe disconnection does not cancel the deadline. Use a single connection per launcher instance.

The launcher does not prescribe a function or file name for application cleanup. `examples/control.js` is an optional helper that emits an `exitRequested` event and exposes `extendExitTimeout()`. Copy it into your application and handle the event there:

```js
const control = require('./control');

control.on('exitRequested', async () => {
    control.extendExitTimeout();
    await stopDatabase(); // Application-specific logic.
    control.extendExitTimeout();
    await stopOtherServices();
    process.exit(0);
});
```

Send further extensions explicitly while making progress if a step takes longer than the configured timeout. The helper does not extend deadlines automatically and does not keep the Node event loop alive. A blocking call such as `spawnSync()` blocks Node's event handling too; applications must use asynchronous operations to receive and handle the request while work is running.

Planned application exit may use the same application-owned cleanup procedure without a tray request. No special message is required when Node exits: the launcher already detects this and closes remaining job processes. A crash or forced kill cannot guarantee application cleanup, particularly for services outside the job.

### Tray notifications

Copy the updated [control helper](examples/control.js) into your app and restart it with a launcher that supports notifications. Use `notify` for a short message that needs no response, even when the terminal is hidden.

```js
const control = require('./control');
await control.notify('Model limit reached. Retrying in 10 minutes.', {
    title: 'LLM API Proxy',
    type: 'warning'
});
```

Calling `control.notify(text)` uses the executable name without its extension and the default type `info`. Other types are `warning` and `error`. The text must contain 1 to 255 UTF-16 code units. The optional title can contain up to 63. Invalid arguments reject the promise with a `TypeError`.

The promise resolves to `true` when the launcher confirms it called Windows without an error. It returns `false` on failure, disconnection or no response within five seconds, including from older launchers. Windows controls how long the banner stays visible and may suppress it. The result cannot confirm that anyone saw it. Your app controls how often it sends notifications.

The pipe request `{"type":"notify","id":"1","message":"Ready","level":"info"}` accepts an optional `title`. The launcher replies with `{"type":"notifyResult","id":"1","accepted":true}` without waiting for dismissal.

### Text alerts

The independent message `{ "type": "alert", "id": "1", "message": "Application message" }` displays a standard Windows information dialog with the application's title. It does not request Exit, alter exitTimeout, or terminate the application. Text supports UTF-8, including fragmented multibyte characters, and is limited to 3000 characters.

After dismissal, the launcher sends `{ "type": "alertDismissed", "id": "1" }`. The optional helper exposes `await control.alert(text)`, resolving true after dismissal or false if no launcher is connected or the pipe disconnects. The helper keeps the connection referenced while waiting for an alert or a restart response. The application decides independently whether to continue or exit after the message.

VerifyAlert.cs and test-alert.js verify real dialogs, Unicode text, acknowledgement, continuing after a plain alert, and a caller that chooses to exit with an error after a message.
