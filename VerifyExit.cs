using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static class VerifyExit
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Wait(Func<bool> predicate, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new Exception(message);
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var assembly = Assembly.LoadFrom(args[0]);
            var type = assembly.GetType("Launcher+Supervisor", true);
            foreach (string mode in new[] { "graceful", "helper", "extend", "stop-extending", "noise", "no-client", "late-client", "natural", "session", "session-timeout" })
            {
                bool session = mode.StartsWith("session");
                string directory = Path.Combine(args[2], mode);
                Directory.CreateDirectory(directory);
                string script = Path.Combine(directory, "index.js");
                File.Copy(args[3], script, true);
                File.Copy(args[4], Path.Combine(directory, "control.js"), true);
                var context = (ApplicationContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                    null, new object[] { args[1], script, directory, new[] { mode }, mode, directory, session ? 10000 : 500 }, null);
                var elapsed = new Stopwatch();
                using (context)
                using (var trigger = new System.Windows.Forms.Timer())
                {
                    string ready = Path.Combine(directory, "ready");
                    Wait(delegate { return File.Exists(ready); }, "Node was not ready: " + mode);
                    var refreshMenu = type.GetMethod("RefreshMenu", BindingFlags.Instance | BindingFlags.NonPublic);
                    refreshMenu.Invoke(context, null);
                    var tray = (NotifyIcon)type.GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                    int available = 0;
                    foreach (ToolStripItem item in tray.ContextMenuStrip.Items) if (item.Available) available++;
                    Check(available == 6, "Headless menu must include both startup options, Restart and Exit");
                    Check(tray.ContextMenuStrip.Items[0].Text == mode, "Incorrect application heading");
                    int childId = Int32.Parse(File.ReadAllText(ready));
                    using (var child = Process.GetProcessById(childId))
                    {
                        bool requested = false;
                        if (session)
                        {
                            // Send only to this test instance. Never broadcast session messages.
                            var window = (NativeWindow)type.GetField("sessionWindow", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                            var query = Stopwatch.StartNew();
                            Check(SendMessage(window.Handle, 0x11, IntPtr.Zero, IntPtr.Zero) == new IntPtr(1), "Session end denied");
                            Check(query.ElapsedMilliseconds < 500, "Session query blocked");
                            SendMessage(window.Handle, 0x16, IntPtr.Zero, IntPtr.Zero);
                            Check(!(bool)type.GetField("exitRequested", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context), "Cancelled session requested exit");
                        }
                        trigger.Interval = 20;
                        trigger.Tick += delegate {
                            if (requested) return;
                            requested = true;
                            elapsed.Start();
                            if (mode == "natural") return;
                            if (session)
                            {
                                var window = (NativeWindow)type.GetField("sessionWindow", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                                SendMessage(window.Handle, 0x11, IntPtr.Zero, IntPtr.Zero);
                                SendMessage(window.Handle, 0x16, new IntPtr(1), IntPtr.Zero);
                                return;
                            }
                            var request = type.GetMethod("RequestExit", BindingFlags.Instance | BindingFlags.NonPublic);
                            var item = (ToolStripMenuItem)type.GetField("exitItem", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                            var restart = (ToolStripMenuItem)type.GetField("restartItem", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                            if (mode == "helper") restart.PerformClick();
                            else request.Invoke(context, null);
                            refreshMenu.Invoke(context, null);
                            Check(!item.Enabled && !restart.Enabled, "Shutdown actions remained enabled");
                            request.Invoke(context, null); // Must not send a second request or reset the deadline.
                            Check((bool)type.GetProperty("RestartRequested", BindingFlags.Instance | BindingFlags.NonPublic)
                                .GetValue(context, null) == (mode == "helper"), "Wrong shutdown action");
                        };
                        trigger.Start();
                        Application.Run(context);
                        trigger.Stop();
                        elapsed.Stop();
                        string expected = mode == "helper" ? "Restarting..." : "Shutting down...";
                        if (mode == "natural" || session) Check(String.IsNullOrEmpty(tray.BalloonTipText), "Unexpected shutdown notification");
                        else Check(tray.BalloonTipText == expected && tray.BalloonTipTitle == mode &&
                            tray.BalloonTipIcon == ToolTipIcon.Info, "Wrong shutdown notification for " + mode);
                        int code = (int)type.GetField("ExitCode", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                        bool graceful = mode == "graceful" || mode == "helper" || mode == "extend" || mode == "late-client" || mode == "natural" || mode == "session";
                        Check(code == (graceful ? 17 : 1), "Wrong exit code for " + mode + ": " + code);
                        if (mode == "extend") Check(elapsed.ElapsedMilliseconds >= 900, "Repeated extensions did not keep Node alive");
                        if (mode == "stop-extending") Check(elapsed.ElapsedMilliseconds >= 800, "Extension was not applied");
                        if (mode == "session-timeout") Check(elapsed.ElapsedMilliseconds >= 2900 && elapsed.ElapsedMilliseconds < 3800, "Wrong session timeout");
                        else if (!graceful) Check(elapsed.ElapsedMilliseconds < 2200, "Timeout was extended unexpectedly: " + mode);
                        if (mode != "no-client" && mode != "natural")
                            Check(File.ReadAllText(Path.Combine(directory, "requests")).Trim() == "1", "Exit requested more than once");
                        context.Dispose(); // Close the job before checking its remaining child.
                        Check(child.WaitForExit(5000), "Descendant survived exit: " + mode);
                    }
                }
                Console.WriteLine("PASS: exit protocol " + mode + " (" + elapsed.ElapsedMilliseconds + " ms)");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
