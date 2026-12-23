using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Drawing;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

internal static class Launcher
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool call = args.Length > 0 && args[0] == "--call";
        try
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string root = Path.GetDirectoryName(exe);
            if (!call)
            {
                if (Native.GetConsoleProcessList(new uint[2], 2) > 1)
                    return StartDetached(exe, root, args);
                Native.FreeConsole();
            }
            Updater.Start(exe);
            string appName = Path.GetFileNameWithoutExtension(exe) + "_init";
            string node = null, appPath = null;
            bool localNode = false;
            foreach (string directory in Directories(root))
            {
                if (node == null && File.Exists(Path.Combine(directory, "node.exe")))
                {
                    node = Path.Combine(directory, "node.exe");
                    localNode = true;
                }
                if (appPath == null) appPath = FindApp(directory, appName);
                if (node != null && appPath != null) break;
            }
            string originalPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string item in originalPath.Split(';'))
            {
                string directory = Environment.ExpandEnvironmentVariables(item.Trim().Trim('"'));
                if (String.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory)) continue;
                if (node == null && File.Exists(Path.Combine(directory, "node.exe")))
                    node = Path.Combine(directory, "node.exe");
                if (appPath == null) appPath = FindApp(directory, appName);
            }
            if (appPath == null) throw new FileNotFoundException("Could not locate the application startup files.");
            string appDirectory = Directory.Exists(appPath) ? appPath : Path.GetDirectoryName(appPath);
            Configuration configuration = ReadConfiguration(appDirectory, Path.GetFileNameWithoutExtension(exe));
            if (node == null) throw new FileNotFoundException("Could not find node.exe in the application stack or PATH.");
            var inherited = new[] { "PATH", "appName", "appPath", "NPM_CONFIG_PREFIX", "NPM_CONFIG_USERCONFIG",
                "NPM_CONFIG_CACHE", "NODE_PATH" }.ToDictionary(key => key, key => Environment.GetEnvironmentVariable(key));
            ConfigureEnvironment(node, localNode, originalPath, appName, appPath, appDirectory);
            if (call) return CallPackageScript(node, root, appDirectory, args);

            bool ownsInstance = false;
            using (var instance = new Mutex(false, @"Local\NodeLauncher_" + PathKey(exe)))
            {
                if (!configuration.MultipleInstances)
                {
                    try { ownsInstance = instance.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsInstance = true; }
                    if (!ownsInstance) return 0;
                }
                try
                {
                    Application.EnableVisualStyles();
                    using (var context = new Supervisor(node, appPath, root, args, Path.GetFileNameWithoutExtension(exe), appDirectory, configuration.ExitTimeout))
                    {
                        Application.Run(context);
                        if (!context.RestartRequested) return context.ExitCode;
                    }
                }
                finally { if (ownsInstance) instance.ReleaseMutex(); }
            }
            Updater.Stop();
            foreach (var item in inherited) Environment.SetEnvironmentVariable(item.Key, item.Value);
            return StartDetached(exe, root, args);
        }
        catch (Exception error)
        {
            if (call) Console.Error.WriteLine(error.Message);
            else MessageBox.Show(error.Message, "Micro Launcher", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally { Updater.Stop(); }
    }

    private static void ConfigureEnvironment(string node, bool localNode, string originalPath, string appName,
        string appPath, string appDirectory)
    {
        string nodeDirectory = Path.GetDirectoryName(node);
        Environment.SetEnvironmentVariable("PATH", nodeDirectory + ";" + appDirectory + ";" + originalPath);
        if (localNode)
        {
            Environment.SetEnvironmentVariable("NPM_CONFIG_PREFIX", nodeDirectory);
            Environment.SetEnvironmentVariable("NPM_CONFIG_USERCONFIG", Path.Combine(nodeDirectory, ".npmrc"));
            Environment.SetEnvironmentVariable("NPM_CONFIG_CACHE", Path.Combine(Path.GetTempPath(), "nodeLauncher", "npm-cache"));
            Environment.SetEnvironmentVariable("NODE_PATH", Path.Combine(nodeDirectory, "node_modules"));
        }
        Environment.SetEnvironmentVariable("appName", appName);
        Environment.SetEnvironmentVariable("appPath", appPath);
    }

    private static int StartDetached(string exe, string root, string[] args)
    {
        // Keep the ordinary tray launch asynchronous when started from an existing shell.
        var startup = new Native.StartupInfo();
        startup.cb = Marshal.SizeOf(startup);
        Native.ProcessInfo info;
        var command = new StringBuilder(Quote(exe) + String.Concat(args.Select(arg => " " + Quote(arg))));
        if (!Native.CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, false,
            0x08000000, IntPtr.Zero, root, ref startup, out info)) Native.Fail();
        Native.CloseHandle(info.Thread);
        Native.CloseHandle(info.Process);
        return 0;
    }

    private static int CallPackageScript(string node, string root, string appDirectory, string[] args)
    {
        if (args.Length < 2 || String.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("-", StringComparison.Ordinal))
            throw new ArgumentException("Usage: --call <script> [-- <arguments>]");
        if (!File.Exists(Path.Combine(appDirectory, "package.json")))
            throw new FileNotFoundException("Could not find package.json in the application directory.");
        string npm = Path.Combine(Path.GetDirectoryName(node), "node_modules", "npm", "bin", "npm-cli.js");
        if (!File.Exists(npm)) throw new FileNotFoundException("Could not find npm beside the selected node.exe.");

        var command = new List<string> { npm, "--prefix", appDirectory, "run", args[1] };
        int firstArgument = args.Length > 2 && args[2] == "--" ? 3 : 2;
        if (args.Length > firstArgument)
        {
            command.Add("--");
            command.AddRange(args.Skip(firstArgument));
        }
        var startInfo = new ProcessStartInfo
        {
            FileName = node,
            Arguments = String.Join(" ", command.Select(Quote)),
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = Native.GetConsoleCP() == 0
        };
        using (var child = Process.Start(startInfo))
        {
            child.WaitForExit();
            return child.ExitCode;
        }
    }

    private sealed class Configuration
    {
        internal bool MultipleInstances;
        internal int ExitTimeout = 5000;
    }

    private static Configuration ReadConfiguration(string directory, string exeName)
    {
        var result = new Configuration();
        string config = Path.Combine(directory, "config.json");
        if (!File.Exists(config)) return result;
        try
        {
            var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(config)) as Dictionary<string, object>;
            if (root == null) throw new FormatException("The root must be a JSON object.");
            object sectionValue;
            if (!root.TryGetValue(exeName, out sectionValue)) return result;
            var section = sectionValue as Dictionary<string, object>;
            if (section == null) throw new FormatException("The application section must be a JSON object.");
            object value;
            if (section.TryGetValue("multipleInstances", out value))
            {
                if (!(value is bool)) throw new FormatException("multipleInstances must be true or false.");
                result.MultipleInstances = (bool)value;
            }
            if (section.TryGetValue("exitTimeout", out value))
            {
                if (!(value is int) || (int)value <= 0)
                    throw new FormatException("exitTimeout must be a positive integer in milliseconds (at most 2147483647).");
                result.ExitTimeout = (int)value;
            }
            return result;
        }
        catch (Exception error)
        {
            throw new InvalidOperationException("Could not read configuration: " + config + Environment.NewLine + error.Message, error);
        }
    }

    internal static string PathKey(string exe)
    {
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(
                Encoding.UTF8.GetBytes(Path.GetFullPath(exe).ToUpperInvariant()))).Replace("-", "");
    }

    // Breadth first, alphabetical, no junction/symlink traversal.
    private static IEnumerable<string> Directories(string root)
    {
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            string directory = pending.Dequeue();
            yield return directory;
            string[] children;
            try { children = Directory.GetDirectories(directory); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }
            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            foreach (string child in children)
            {
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Enqueue(child);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string FindApp(string directory, string name)
    {
        string file = Path.Combine(directory, name + ".js");
        if (File.Exists(file)) return Path.GetFullPath(file);
        if (Directory.Exists(directory) && String.Equals(Path.GetFileName(directory.TrimEnd('\\', '/')), name, StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(directory);
        string folder = Path.Combine(directory, name);
        return Directory.Exists(folder) ? Path.GetFullPath(folder) : null;
    }

    internal static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') result.Append('\\', slashes * 2 + 1);
            else result.Append('\\', slashes);
            result.Append(c);
            slashes = 0;
        }
        result.Append('\\', slashes * 2);
        return result.Append('"').ToString();
    }

    private sealed class StartupPreferences
    {
        private readonly string runKey;
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private readonly string command, valueName, file;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();

        internal StartupPreferences(string exe, string registryPath = RunKey)
        {
            runKey = registryPath;
            command = "\"" + exe + "\"";
            valueName = "MicroLauncher_" + PathKey(exe);
            file = Path.ChangeExtension(exe, ".json");
        }

        internal bool WithWindows()
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKey))
                return key != null && String.Equals(key.GetValue(valueName) as string, command, StringComparison.OrdinalIgnoreCase);
        }

        internal void SetWithWindows(bool enabled)
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runKey))
            {
                if (enabled) key.SetValue(valueName, command);
                else key.DeleteValue(valueName, false);
            }
        }

        private Dictionary<string, object> Read()
        {
            if (!File.Exists(file)) return new Dictionary<string, object>();
            var settings = json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
            if (settings == null) throw new InvalidDataException("Expected a JSON object in " + file);
            return settings;
        }

        internal bool Minimized()
        {
            object value;
            return Read().TryGetValue("startMinimized", out value) && value is bool && (bool)value;
        }

        internal void SetMinimized(bool enabled)
        {
            var settings = Read();
            settings["startMinimized"] = enabled;
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(settings));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { File.Delete(temp); }
        }
    }

    private sealed class Supervisor : ApplicationContext
    {
        // Session broadcasts reach top-level windows, not message-only windows.
        private sealed class SessionWindow : NativeWindow
        {
            private readonly Supervisor owner;

            internal SessionWindow(Supervisor owner)
            {
                this.owner = owner;
                CreateHandle(new CreateParams());
            }

            protected override void WndProc(ref Message message)
            {
                const int WM_QUERYENDSESSION = 0x0011, WM_ENDSESSION = 0x0016;
                if (message.Msg == WM_QUERYENDSESSION)
                {
                    message.Result = new IntPtr(1);
                    return;
                }
                if (message.Msg == WM_ENDSESSION)
                {
                    if (message.WParam != IntPtr.Zero) owner.EndSession();
                    message.Result = IntPtr.Zero;
                    return;
                }
                base.WndProc(ref message);
            }
        }

        private readonly SessionWindow sessionWindow;
        private bool endingSession;
        private IntPtr job, process;
        private readonly NotifyIcon tray;
        private readonly System.Windows.Forms.Timer timer;
        private readonly ToolStripMenuItem exitItem, restartItem;
        internal bool RestartRequested { get; private set; }
        private readonly ToolStripMenuItem showItem, hideItem, windowsItem, minimizedItem;
        private readonly StartupPreferences preferences;
        private readonly Thread uiThread = Thread.CurrentThread;
        private readonly string appTitle;
        private bool shutdownAnnounced;
        private bool startHidden;
        private readonly Dictionary<IntPtr, uint> restored = new Dictionary<IntPtr, uint>();
        private long restoreDeadline;
        private bool focusAttempted;
        private long nextHideCheck;
        private readonly ToolStripSeparator windowSeparator;
        private NamedPipeServerStream controlPipe;
        private readonly object exitLock = new object();
        private readonly object writeLock = new object();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly int exitTimeout;
        private bool exitRequested, exitSent, stopping;
        private long exitDeadline;
        private readonly Dictionary<uint, IntPtr> registeredConsoles = new Dictionary<uint, IntPtr>();
        private readonly Dictionary<IntPtr, HiddenWindow> hidden = new Dictionary<IntPtr, HiddenWindow>();
        private readonly Queue<AlertMessage> alerts = new Queue<AlertMessage>();
        private readonly Queue<Action<string>> notifications = new Queue<Action<string>>();
        private bool alertVisible;
        private sealed class AlertMessage
        {
            internal string Id, Text;
        }
        private sealed class HiddenWindow
        {
            internal IntPtr Source;
            internal uint SourcePid, WindowPid;
            internal int ShowCommand;
        }
        internal int ExitCode;

        internal Supervisor(string node, string app, string cwd, string[] args, string title, string appDirectory, int exitTimeout)
        {
            this.exitTimeout = exitTimeout;
            appTitle = title;
            preferences = new StartupPreferences(Path.Combine(cwd, title + ".exe"));
            job = Native.CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) Native.Fail();
            try
            {
                string pipeName = "NodeLauncher_" + Guid.NewGuid().ToString("N");
                var security = new PipeSecurity();
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
                controlPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 4096, 4096, security);
                string previousPipe = Environment.GetEnvironmentVariable("NODE_LAUNCHER_PIPE");
                var limits = new Native.ExtendedLimits();
                limits.Basic.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE
                if (!Native.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf(limits))) Native.Fail();
                var startup = new Native.StartupInfo();
                startup.cb = Marshal.SizeOf(startup);
                Native.ProcessInfo info;
                string command = Quote(node) + " " + Quote(app) + String.Concat(args.Select(a => " " + Quote(a)));
                Environment.SetEnvironmentVariable("NODE_LAUNCHER_PIPE", @"\\.\pipe\" + pipeName);
                try
                {
                    if (!Native.CreateProcess(node, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false,
                        0x08000004, IntPtr.Zero, cwd, ref startup, out info)) Native.Fail();
                }
                finally { Environment.SetEnvironmentVariable("NODE_LAUNCHER_PIPE", previousPipe); }
                process = info.Process;
                try
                {
                    if (!Native.AssignProcessToJobObject(job, process))
                    {
                        Native.TerminateProcess(process, 1);
                        Native.Fail();
                    }
                    if (Native.ResumeThread(info.Thread) == UInt32.MaxValue) Native.Fail();
                }
                finally { Native.CloseHandle(info.Thread); }
                tray = new NotifyIcon();
                string customIcon = Path.Combine(appDirectory, "icon.ico");
                tray.Icon = File.Exists(customIcon) ? new Icon(customIcon) :
                    Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName) ?? (Icon)SystemIcons.Application.Clone();
                var menu = new ContextMenuStrip();
                menu.Items.Add(new ToolStripLabel(title) { Enabled = false });
                showItem = (ToolStripMenuItem)menu.Items.Add("Show", null, delegate { ShowHidden(); });
                hideItem = (ToolStripMenuItem)menu.Items.Add("Hide", null, delegate { HideVisible(); });
                windowSeparator = new ToolStripSeparator();
                menu.Items.Add(windowSeparator);
                windowsItem = (ToolStripMenuItem)menu.Items.Add("Start with Windows", null,
                    delegate { ToggleOption(windowsItem, preferences.SetWithWindows); });
                minimizedItem = (ToolStripMenuItem)menu.Items.Add("Start minimized", null,
                    delegate { ToggleOption(minimizedItem, preferences.SetMinimized); });
                ReadOption(minimizedItem, preferences.Minimized);
                startHidden = minimizedItem.Enabled && minimizedItem.Checked;
                menu.Items.Add(new ToolStripSeparator());
                restartItem = (ToolStripMenuItem)menu.Items.Add("Restart", null, delegate { RequestShutdown(true); });
                exitItem = (ToolStripMenuItem)menu.Items.Add("Exit", null, delegate { RequestExit(); });
                menu.Opening += delegate { RefreshMenu(); };
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate {
                    PruneHidden(ProcessIds());
                    if (hidden.Count > 0) ShowHidden(); else HideVisible();
                };
                tray.Visible = true;
                timer = new System.Windows.Forms.Timer();
                timer.Interval = 50;
                timer.Tick += delegate { Refresh(title); };
                sessionWindow = new SessionWindow(this);
                var pipeThread = new Thread(ControlLoop);
                pipeThread.IsBackground = true;
                pipeThread.Start();
                Refresh(title);
                timer.Start();
            }
            catch { Dispose(); throw; }
        }

        private void StopForRestart()
        {
            if (!Native.TerminateJobObject(job, 1)) Native.Fail();
            var wait = Stopwatch.StartNew();
            while (ProcessIds().Count != 0)
            {
                if (wait.ElapsedMilliseconds > 5000) throw new TimeoutException("Processes did not stop. Restart cancelled.");
                Thread.Sleep(20);
            }
        }

        private void RequestExit() { RequestShutdown(false); }

        private void EndSession()
        {
            lock (exitLock)
            {
                if (endingSession || stopping) return;
                endingSession = true;
                RestartRequested = false;
                long limit = clock.ElapsedMilliseconds + 3000;
                exitDeadline = exitRequested ? Math.Min(exitDeadline, limit) : limit;
                exitRequested = true;
            }
            timer.Stop();
            ThreadPool.QueueUserWorkItem(delegate { SendExitRequest(); });
            // Windows can end the session as soon as this handler returns.
            uint remaining = (uint)Math.Max(0, exitDeadline - clock.ElapsedMilliseconds);
            uint code;
            ExitCode = Native.WaitForSingleObject(process, remaining) == 0 && Native.GetExitCodeProcess(process, out code)
                ? unchecked((int)code) : 1;
            Native.TerminateJobObject(job, 1);
            ExitThread();
        }

        private void RequestShutdown(bool restart)
        {
            lock (exitLock)
            {
                if (exitRequested || stopping) return;
                RestartRequested = restart;
                exitRequested = true;
                exitDeadline = clock.ElapsedMilliseconds + exitTimeout;
            }
            ThreadPool.QueueUserWorkItem(delegate { SendExitRequest(); });
            if (Thread.CurrentThread == uiThread) AnnounceShutdown();
        }

        // Pipe requests arrive on a worker. Only the UI thread touches the tray.
        private void AnnounceShutdown()
        {
            lock (exitLock)
            {
                if (endingSession || !exitRequested || shutdownAnnounced) return;
                shutdownAnnounced = true;
            }
            restartItem.Enabled = exitItem.Enabled = false;
            Notify(null, RestartRequested ? "Restarting..." : "Shutting down...", null, appTitle, ToolTipIcon.Info);
        }

        private void SendExitRequest()
        {
            try
            {
                lock (writeLock)
                {
                    lock (exitLock)
                    {
                        if (stopping || !exitRequested || exitSent || !controlPipe.IsConnected) return;
                        exitSent = true;
                    }
                    byte[] message = Encoding.UTF8.GetBytes("{\"type\":\"exitRequested\"}\n");
                    controlPipe.Write(message, 0, message.Length);
                    controlPipe.Flush();
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private void ControlLoop()
        {
            try
            {
                controlPipe.WaitForConnection();
                SendExitRequest(); // Also handles Exit clicked before JS connects.
                var line = new StringBuilder();
                var buffer = new byte[1024];
                var characters = new char[Encoding.UTF8.GetMaxCharCount(1024)];
                var decoder = Encoding.UTF8.GetDecoder();
                int count;
                while ((count = controlPipe.Read(buffer, 0, buffer.Length)) != 0)
                {
                    int length = decoder.GetChars(buffer, 0, count, characters, 0);
                    for (int i = 0; i < length; i++)
                    {
                        if (characters[i] == '\n')
                        {
                            HandleControlMessage(line.ToString());
                            line.Length = 0;
                        }
                        else
                        {
                            if (line.Length >= 32768) return;
                            line.Append(characters[i]);
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private void HandleControlMessage(string message)
        {
            try
            {
                var data = new JavaScriptSerializer().DeserializeObject(message) as Dictionary<string, object>;
                object type;
                if (data == null || !data.TryGetValue("type", out type)) return;
                if (Object.Equals(type, "restart"))
                {
                    RequestShutdown(true);
                    return;
                }
                if (Object.Equals(type, "alert") || Object.Equals(type, "notify"))
                {
                    object id, text;
                    if (!data.TryGetValue("id", out id) || !(id is string) || ((string)id).Length > 64 ||
                        !data.TryGetValue("message", out text) || !(text is string) ||
                        ((string)text).Length == 0 || ((string)text).Length > 3000) return;
                    if (Object.Equals(type, "notify"))
                    {
                        object caption, level;
                        if (((string)text).Length > 255 || ((string)text).Contains("\0")) return;
                        if (data.TryGetValue("title", out caption) && (!(caption is string) ||
                            ((string)caption).Length > 63 || ((string)caption).Contains("\0"))) return;
                        var icon = ToolTipIcon.Info;
                        if (data.TryGetValue("level", out level))
                        {
                            if (Object.Equals(level, "warning")) icon = ToolTipIcon.Warning;
                            else if (Object.Equals(level, "error")) icon = ToolTipIcon.Error;
                            else if (!Object.Equals(level, "info")) return;
                        }
                        lock (notifications) notifications.Enqueue(title =>
                            Notify((string)id, (string)text, (string)caption, title, icon));
                    }
                    else lock (alerts) alerts.Enqueue(new AlertMessage { Id = (string)id, Text = (string)text });
                    return;
                }
                if (Object.Equals(type, "registerProcess"))
                {
                    object value;
                    if (!data.TryGetValue("pid", out value) || !(value is int) || (int)value <= 0) return;
                    int pid = (int)value;
                    bool success = false;
                    int error = 0;
                    IntPtr child = Native.OpenProcess(0x0101, false, (uint)pid); // SET_QUOTA | TERMINATE
                    if (child != IntPtr.Zero)
                    {
                        try { success = Native.AssignProcessToJobObject(job, child); error = success ? 0 : Marshal.GetLastWin32Error(); }
                        finally { Native.CloseHandle(child); }
                    }
                    else error = Marshal.GetLastWin32Error();
                    if (success && Native.GetConsoleWindow() == IntPtr.Zero && Native.AttachConsole((uint)pid))
                    {
                        try { lock (registeredConsoles) registeredConsoles[(uint)pid] = Native.GetConsoleWindow(); }
                        finally { Native.FreeConsole(); }
                    }
                    byte[] response = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new {
                        type = "processRegistered", pid = pid, success = success, error = error
                    }) + "\n");
                    lock (writeLock) { controlPipe.Write(response, 0, response.Length); controlPipe.Flush(); }
                    return;
                }
                if (!Object.Equals(type, "extendExitTimeout")) return;
                lock (exitLock)
                {
                    long now = clock.ElapsedMilliseconds;
                    if (!endingSession && !stopping && exitRequested && now < exitDeadline) exitDeadline = now + exitTimeout;
                }
            }
            catch (ArgumentException) { } // Invalid protocol messages do not extend the timeout.
            catch (InvalidOperationException) { }
            catch (IOException) { }
        }

        private HashSet<int> ProcessIds()
        {
            int size = 32768;
            while (true)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    uint returned;
                    if (!Native.QueryInformationJobObject(job, 3, buffer, (uint)size, out returned))
                    {
                        if (Marshal.GetLastWin32Error() == 234) { size *= 2; continue; }
                        Native.Fail();
                    }
                    int count = Marshal.ReadInt32(buffer, 4);
                    var result = new HashSet<int>();
                    for (int i = 0; i < count; i++)
                        result.Add((int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64());
                    return result;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        private void Notify(string id, string text, string caption, string title, ToolTipIcon icon)
        {
            if (String.IsNullOrEmpty(caption)) caption = title.Length > 63 ? title.Substring(0, 63) : title;
            bool accepted = false;
            try
            {
                tray.BalloonTipTitle = caption;
                tray.BalloonTipText = text;
                tray.BalloonTipIcon = icon;
                tray.ShowBalloonTip(5000);
                accepted = true;
            }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException) { }
            if (id == null) return;
            ThreadPool.QueueUserWorkItem(delegate {
                byte[] response = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new {
                    type = "notifyResult", id, accepted
                }) + "\n");
                try { lock (writeLock) { controlPipe.Write(response, 0, response.Length); controlPipe.Flush(); } }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            });
        }

        private void Refresh(string title)
        {
            try
            {
                Action<string> notification = null;
                lock (notifications) if (notifications.Count > 0) notification = notifications.Dequeue();
                if (notification != null) notification(title);
                AnnounceShutdown();
                if (alertVisible) return;
                AlertMessage alert = null;
                lock (alerts) { if (alerts.Count > 0) alert = alerts.Dequeue(); }
                if (alert != null)
                {
                    alertVisible = true;
                    try { MessageBox.Show(alert.Text, title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
                    finally { alertVisible = false; }
                    if (endingSession) return;
                    try
                    {
                        byte[] response = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new {
                            type = "alertDismissed", id = alert.Id
                        }) + "\n");
                        lock (writeLock) { controlPipe.Write(response, 0, response.Length); controlPipe.Flush(); }
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
                uint code;
                if (Native.WaitForSingleObject(process, 0) == 0)
                {
                    if (Native.GetExitCodeProcess(process, out code)) ExitCode = unchecked((int)code);
                    ExitThread();
                    return;
                }
                bool timedOut;
                lock (exitLock) timedOut = exitRequested && clock.ElapsedMilliseconds >= exitDeadline;
                if (timedOut)
                {
                    ExitCode = 1;
                    ExitThread();
                    return;
                }
                if (restored.Count > 0) FocusRestored();
                if (startHidden && clock.ElapsedMilliseconds >= nextHideCheck)
                {
                    HideVisible();
                    nextHideCheck = clock.ElapsedMilliseconds + (clock.ElapsedMilliseconds < 5000 ? 50 : 500);
                }
                if (clock.ElapsedMilliseconds - lastTooltipUpdate < 750) return;
                lastTooltipUpdate = clock.ElapsedMilliseconds;
                var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var image = new StringBuilder(512);
                var ids = ProcessIds();
                ulong privateBytes = 0;
                bool complete = true;
                foreach (int pid in ids)
                {
                    // Process.ProcessName on .NET Framework can enumerate the entire system per PID.
                    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
                    IntPtr handle = Native.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
                    if (handle == IntPtr.Zero) { complete = false; continue; }
                    try
                    {
                        Native.MemoryCounters counters;
                        if (Native.GetProcessMemoryInfo(handle, out counters, Native.CountersSize) &&
                            counters.Size >= Native.CountersSize)
                            privateBytes += counters.PrivateWorkingSetSize.ToUInt64();
                        else complete = false;
                        int size = image.Capacity;
                        if (!Native.QueryFullProcessImageName(handle, 0, image, ref size))
                        {
                            if (Marshal.GetLastWin32Error() != 122) continue; // ERROR_INSUFFICIENT_BUFFER
                            image.EnsureCapacity(32768);
                            size = image.Capacity;
                            if (!Native.QueryFullProcessImageName(handle, 0, image, ref size)) continue;
                        }
                        string path = image.ToString();
                        string name = Path.GetFileNameWithoutExtension(path.Substring(path.LastIndexOf('\\') + 1));
                        if (!ConsoleHelpers.Contains(name)) names.Add(name);
                    }
                    finally { Native.CloseHandle(handle); }
                }
                string text = Tooltip(title, names, ids.Count, complete ? (ulong?)privateBytes : null);
                if (tray.Text != text) tray.Text = text;
            }
            catch (Exception error)
            {
                timer.Stop();
                MessageBox.Show(error.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                ExitCode = 1;
                ExitThread();
            }
        }

        private long lastTooltipUpdate = -750;

        private static readonly HashSet<string> ConsoleHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "conhost", "OpenConsole", "cmd", "powershell", "pwsh", "wscript", "cscript" };

        private static string Tooltip(string title, IEnumerable<string> names, int count, ulong? bytes)
        {
            string memory = bytes.HasValue ? ((bytes.Value + 524288) / 1048576) + " MB" : "N/A";
            string summary = count + (count == 1 ? " process | " : " processes | ") + memory;
            string list = String.Join(", ", names);
            // Reserve the last line even when the title alone would exceed the WinForms limit.
            int space = 63 - summary.Length - 1;
            string header = list.Length == 0 ? title : title + "\n" + list;
            if (header.Length > space)
            {
                int cut = space - 3;
                if (char.IsHighSurrogate(header[cut - 1])) cut--;
                header = header.Substring(0, cut).TrimEnd('\n', ',', ' ') + "...";
            }
            return header + "\n" + summary;
        }

        private Dictionary<IntPtr, HiddenWindow> VisibleManagedWindows(HashSet<int> ids)
        {
            var result = new Dictionary<IntPtr, HiddenWindow>();
            Native.EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                uint pid;
                Native.GetWindowThreadProcessId(window, out pid);
                if (ids.Contains((int)pid))
                {
                    IntPtr target = window;
                    var className = new StringBuilder(256);
                    Native.GetClassName(window, className, className.Capacity);
                    // Hiding a ConPTY proxy only minimizes its terminal. Hide its owner instead.
                    if (className.ToString() == "PseudoConsoleWindow" || className.ToString() == "ConsoleWindowClass")
                    {
                        IntPtr owner = Native.GetAncestor(window, 3); // GA_ROOTOWNER
                        if (owner != IntPtr.Zero) target = owner;
                    }
                    int cloaked;
                    if (!Native.IsWindowVisible(target) ||
                        (Native.DwmGetWindowAttribute(target, 14, out cloaked, 4) == 0 && cloaked != 0)) return true;
                    uint targetPid;
                    Native.GetWindowThreadProcessId(target, out targetPid);
                    result[target] = new HiddenWindow {
                        Source = window, SourcePid = pid, WindowPid = targetPid,
                        ShowCommand = Native.IsIconic(target) ? 2 : Native.IsZoomed(target) ? 3 : 5
                    };
                }
                return true;
            }, IntPtr.Zero);
            lock (registeredConsoles)
            {
                foreach (var entry in registeredConsoles)
                {
                    if (!ids.Contains((int)entry.Key) || !Native.IsWindow(entry.Value)) continue;
                    IntPtr target = Native.GetAncestor(entry.Value, 3);
                    if (target == IntPtr.Zero) target = entry.Value;
                    int cloaked;
                    if (!Native.IsWindowVisible(target) ||
                        (Native.DwmGetWindowAttribute(target, 14, out cloaked, 4) == 0 && cloaked != 0)) continue;
                    uint pid;
                    Native.GetWindowThreadProcessId(target, out pid);
                    result[target] = new HiddenWindow {
                        Source = IntPtr.Zero, SourcePid = entry.Key, WindowPid = pid,
                        ShowCommand = Native.IsIconic(target) ? 2 : Native.IsZoomed(target) ? 3 : 5
                    };
                }
            }
            return result;
        }

        private bool CanRestore(IntPtr window, HiddenWindow record, HashSet<int> ids)
        {
            uint pid, sourcePid;
            Native.GetWindowThreadProcessId(window, out pid);
            sourcePid = record.SourcePid;
            if (record.Source != IntPtr.Zero) Native.GetWindowThreadProcessId(record.Source, out sourcePid);
            return pid == record.WindowPid && sourcePid == record.SourcePid &&
                ids.Contains((int)sourcePid) && Native.IsWindow(window) && !Native.IsWindowVisible(window);
        }

        private void PruneHidden(HashSet<int> ids)
        {
            foreach (var entry in hidden.ToArray())
                if (!CanRestore(entry.Key, entry.Value, ids)) hidden.Remove(entry.Key);
        }

        private static void ReadOption(ToolStripMenuItem item, Func<bool> read)
        {
            try { item.Checked = read(); item.Enabled = true; item.ToolTipText = ""; }
            catch (Exception error) { item.Enabled = false; item.ToolTipText = error.Message; }
        }

        private void ToggleOption(ToolStripMenuItem item, Action<bool> write)
        {
            try { write(!item.Checked); item.Checked = !item.Checked; }
            catch (Exception error) { MessageBox.Show(error.Message, item.Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        private void RefreshMenu()
        {
            var ids = ProcessIds();
            PruneHidden(ids);
            ReadOption(windowsItem, preferences.WithWindows);
            ReadOption(minimizedItem, preferences.Minimized);
            showItem.Available = hidden.Count > 0;
            hideItem.Available = VisibleManagedWindows(ids).Count > 0;
            windowSeparator.Available = showItem.Available || hideItem.Available;
            lock (exitLock) restartItem.Enabled = exitItem.Enabled = !exitRequested && !stopping;
        }

        private void HideVisible()
        {
            restored.Clear();
            var ids = ProcessIds();
            PruneHidden(ids);
            foreach (var entry in VisibleManagedWindows(ids))
            {
                if (hidden.ContainsKey(entry.Key)) continue;
                hidden[entry.Key] = entry.Value;
                Native.ShowWindowAsync(entry.Key, 0);
            }
        }

        private void ShowHidden()
        {
            startHidden = false;
            var ids = ProcessIds();
            foreach (var entry in hidden)
            {
                if (CanRestore(entry.Key, entry.Value, ids) && Native.ShowWindowAsync(entry.Key, entry.Value.ShowCommand))
                    restored[entry.Key] = entry.Value.WindowPid;
            }
            hidden.Clear();
            focusAttempted = false;
            restoreDeadline = clock.ElapsedMilliseconds + 1500;
        }

        // ShowWindowAsync queues the restore on another process's UI thread.
        private void FocusRestored()
        {
            if (clock.ElapsedMilliseconds > restoreDeadline) { restored.Clear(); return; }
            foreach (var entry in restored.ToArray())
            {
                IntPtr window = entry.Key;
                if (!Native.IsWindowVisible(window) || Native.IsIconic(window)) continue;
                restored.Remove(window);
                uint pid;
                Native.GetWindowThreadProcessId(window, out pid);
                if (pid != entry.Value) continue;
                if (!focusAttempted)
                {
                    focusAttempted = true;
                    if (Native.GetForegroundWindow() == window || Native.SetForegroundWindow(window)) continue;
                }
                var flash = new Native.FlashInfo { Window = window, Flags = 2, Count = 3 };
                flash.Size = (uint)Marshal.SizeOf(flash);
                Native.FlashWindowEx(ref flash);
            }
        }

        protected override void ExitThreadCore()
        {
            if (timer != null) timer.Stop();
            lock (exitLock) stopping = true;
            AnnounceShutdown();
            if (tray != null) tray.Visible = false;
            if (RestartRequested)
            {
                try { StopForRestart(); }
                catch { RestartRequested = false; throw; }
            }
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            lock (exitLock) stopping = true;
            if (disposing)
            {
                if (controlPipe != null) controlPipe.Dispose();
                if (sessionWindow != null && sessionWindow.Handle != IntPtr.Zero) sessionWindow.DestroyHandle();
                if (timer != null) timer.Dispose();
                if (tray != null)
                {
                    tray.Visible = false;
                    if (tray.ContextMenuStrip != null) tray.ContextMenuStrip.Dispose();
                    if (tray.Icon != null) tray.Icon.Dispose();
                    tray.Dispose();
                }
            }
            if (job != IntPtr.Zero) { Native.CloseHandle(job); job = IntPtr.Zero; }
            if (process != IntPtr.Zero) { Native.CloseHandle(process); process = IntPtr.Zero; }
            base.Dispose(disposing);
        }
    }

    private static class Native
    {
        internal static void Fail() { throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
        [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
        {
            internal long PerProcess, PerJob;
            internal uint LimitFlags;
            internal UIntPtr MinWorkingSet, MaxWorkingSet;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimits
        {
            internal BasicLimits Basic;
            internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo
        {
            internal int cb;
            internal string reserved, desktop, title;
            internal uint x, y, width, height, charsX, charsY, fill, flags;
            internal ushort show, reservedSize;
            internal IntPtr reservedPtr, input, output, error;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInfo { internal IntPtr Process, Thread; internal uint Pid, Tid; }
        internal delegate bool EnumCallback(IntPtr window, IntPtr param);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(IntPtr job, int type, ref ExtendedLimits limits, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool QueryInformationJobObject(IntPtr job, int type, IntPtr info, uint size, out uint returned);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfo startup, out ProcessInfo info);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        // PROCESS_MEMORY_COUNTERS_EX2. Older systems may return only the common prefix.
        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryCounters
        {
            internal uint Size, PageFaultCount;
            internal UIntPtr PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged;
            internal UIntPtr Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSetSize;
            internal ulong SharedCommitUsage;
        }
        internal static readonly uint CountersSize = (uint)Marshal.SizeOf(typeof(MemoryCounters));
        [DllImport("psapi.dll")]
        internal static extern bool GetProcessMemoryInfo(IntPtr process, out MemoryCounters counters, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool QueryFullProcessImageName(IntPtr process, uint flags, [Out] StringBuilder image, ref int size);
        [DllImport("kernel32.dll")] internal static extern IntPtr GetConsoleWindow();
        [DllImport("kernel32.dll")] internal static extern uint GetConsoleCP();
        [DllImport("kernel32.dll")] internal static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AttachConsole(uint pid);
        [DllImport("kernel32.dll")] internal static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateJobObject(IntPtr job, uint code);
        [DllImport("kernel32.dll")] internal static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")] internal static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll")] internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumCallback callback, IntPtr param);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr window);
        [StructLayout(LayoutKind.Sequential)] internal struct FlashInfo
        {
            internal uint Size;
            internal IntPtr Window;
            internal uint Flags, Count, Timeout;
        }
        [DllImport("user32.dll")] internal static extern bool FlashWindowEx(ref FlashInfo info);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder name, int length);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] internal static extern bool IsZoomed(IntPtr window);
        [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    }
}
