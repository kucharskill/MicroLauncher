using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class VerifyAlert
{
    private delegate bool WindowVisitor(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    private static string Text(IntPtr window) { var result = new StringBuilder(8192); GetWindowText(window, result, result.Capacity); return result.ToString(); }
    [STAThread] private static int Main(string[] args)
    {
        try
        {
            var type = Assembly.LoadFrom(args[0]).GetType("Launcher+Supervisor", true);
            foreach (string mode in new[] { "message", "startup-error", "notify", "notify-warning" })
            {
                bool notification = mode.StartsWith("notify");
                string directory = Path.Combine(args[2], mode);
                Directory.CreateDirectory(directory);
                string script = Path.Combine(directory, "index.js");
                File.Copy(args[3], script, true);
                File.Copy(args[4], Path.Combine(directory, "control.js"), true);
                const string title = "Launcher alert verification";
                bool shown = false, exitRequested = false;
                Exception failure = null;
                var clock = Stopwatch.StartNew();
                using (var context = (ApplicationContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                    null, new object[] { args[1], script, directory, new[] { mode }, title, directory, 2000 }, null))
                using (var timer = new Timer())
                {
                    timer.Interval = 25;
                    timer.Tick += delegate {
                        try
                        {
                            EnumWindows(delegate(IntPtr window, IntPtr data) {
                                uint pid; GetWindowThreadProcessId(window, out pid);
                                if (pid != (uint)Process.GetCurrentProcess().Id || Text(window) != title) return true;
                                bool matches = false;
                                string expected = File.ReadAllText(Path.Combine(directory, "message"));
                                EnumChildWindows(window, delegate(IntPtr child, IntPtr unused) {
                                    if (Text(child).Replace("\r\n", "\n") == expected) matches = true;
                                    return true;
                                }, IntPtr.Zero);
                                SendMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero); // Close the verified dialog.
                                if (!matches) throw new Exception("Alert text was corrupted or missing.");
                                shown = true;
                                return true;
                            }, IntPtr.Zero);
                            if (clock.ElapsedMilliseconds > 15000) throw new Exception("Alert verification timed out.");
                            string ack = Path.Combine(directory, "ack");
                            if (mode != "startup-error" && File.Exists(ack) && !exitRequested)
                            {
                                if (notification)
                                {
                                    var tray = (NotifyIcon)type.GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                                    if (tray.BalloonTipTitle != (mode == "notify" ? title : "Micro Launcher test") ||
                                        tray.BalloonTipIcon != (mode == "notify" ? ToolTipIcon.Info : ToolTipIcon.Warning) ||
                                        tray.BalloonTipText != File.ReadAllText(Path.Combine(directory, "message")))
                                        throw new Exception("Incorrect notification content.");
                                }
                                using (var node = Process.GetProcessById(Int32.Parse(File.ReadAllText(ack))))
                                    if (node.HasExited) throw new Exception("Displaying an alert stopped Node.");
                                exitRequested = true;
                                type.GetMethod("RequestExit", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, null);
                            }
                        }
                        catch (Exception error) { failure = error; context.ExitThread(); }
                    };
                    timer.Start();
                    Application.Run(context);
                    if (failure != null) throw failure;
                    if (shown == notification || !File.Exists(Path.Combine(directory, "ack"))) throw new Exception("Unexpected dialog or missing acknowledgement.");
                    int code = (int)type.GetField("ExitCode", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                    if (code != (mode == "startup-error" ? 1 : 17)) throw new Exception("Unexpected exit code: " + code);
                }
                Console.WriteLine("PASS: alert protocol " + mode);
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
