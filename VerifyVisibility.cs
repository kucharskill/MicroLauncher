using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// Integration test: use the real Supervisor with a visible console and an unrelated window.
internal static class VerifyVisibility
{
    private delegate bool Callback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    private static IntPtr Find(string title)
    {
        IntPtr match = IntPtr.Zero;
        EnumWindows(delegate(IntPtr window, IntPtr unused) {
            var text = new StringBuilder(512);
            GetWindowText(window, text, text.Capacity);
            int cloaked;
            if (text.ToString().Contains(title) && IsWindowVisible(window) &&
                (DwmGetWindowAttribute(window, 14, out cloaked, 4) != 0 || cloaked == 0))
                match = GetAncestor(window, 3);
            return true;
        }, IntPtr.Zero);
        return match;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void CheckMenu(Type type, ApplicationContext context, string title, bool show, bool hide)
    {
        type.GetMethod("RefreshMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, null);
        var tray = (NotifyIcon)type.GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
        Check(tray.ContextMenuStrip.Items[0].Text == title, "Application menu heading is missing");
        Check(!tray.ContextMenuStrip.Items[0].Enabled, "Application heading is clickable");
        foreach (string name in new[] { "showItem", "hideItem", "windowSeparator" })
        {
            var item = (ToolStripItem)type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
            bool expected = name == "showItem" ? show : name == "hideItem" ? hide : show || hide;
            Check(item.Available == expected, "Unexpected menu availability: " + name);
        }
    }

    private static void Wait(Func<bool> predicate, string message)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new Exception(message);
            Application.DoEvents();
            Thread.Sleep(50);
        }
    }

    // Signal CMD before disposing the job. A forced exit can leave a terminal tab open.
    private sealed class ConsoleLifetime : IDisposable
    {
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        private readonly ApplicationContext context;
        private readonly string signal;

        internal ConsoleLifetime(ApplicationContext context, string signal)
        {
            this.context = context;
            this.signal = signal;
        }

        public void Dispose()
        {
            File.WriteAllText(signal, "");
            var process = (IntPtr)context.GetType().GetField("process", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
            Check(WaitForSingleObject(process, 5000) == 0, "Test console did not exit normally");
            File.Delete(signal);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string directory = args[2];
            Directory.CreateDirectory(directory);
            string title = "Visibility-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string script = Path.Combine(directory, "index.js");
            string signal = Path.Combine(directory, title + ".stop");
            File.WriteAllLines(Path.Combine(directory, "visibility.cmd"), new[] {
                "@echo off", "title " + title, ":wait",
                "if exist \"%~dp0" + title + ".stop\" exit /b 0",
                "timeout /t 1 /nobreak >nul", "goto wait"
            });
            File.WriteAllText(script,
                "require('child_process').spawnSync(process.env.ComSpec, ['/d','/s','/c','\"start \"\" /wait cmd.exe /d /c visibility.cmd\"'], {windowsHide:true,windowsVerbatimArguments:true});");
            var assembly = Assembly.LoadFrom(args[0]);
            var type = assembly.GetType("Launcher+Supervisor", true);
            var context = (ApplicationContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { args[1], script, directory, new string[0], title, directory, 5000 }, null);
            using (context)
            using (new ConsoleLifetime(context, signal))
            using (var unrelated = new Form())
            using (var previouslyHidden = new Form())
            {
                unrelated.Text = "Unrelated test window";
                unrelated.Show();
                IntPtr hiddenHandle = previouslyHidden.Handle;
                Wait(delegate { return Find(title) != IntPtr.Zero; }, "No visible console window");
                var icon = (NotifyIcon)type.GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(context);
                Wait(delegate {
                    return icon.Text.Contains("node") && icon.Text.Contains(" processes | ");
                }, "Tooltip did not count the child console and Node");
                Check(icon.Text.StartsWith(title + "\n") && !icon.Text.Contains(".exe") &&
                    !icon.Text.Contains("cmd") && !icon.Text.Contains("conhost") &&
                    (icon.Text.EndsWith(" MB") || icon.Text.EndsWith("N/A")), "Unexpected tooltip: " + icon.Text);
                var tooltip = type.GetMethod("Tooltip", BindingFlags.Static | BindingFlags.NonPublic);
                string longTip = (string)tooltip.Invoke(null, new object[] { new string('x', 80), new[] { "node" }, 12, 193000000UL });
                Check(longTip.Length <= 63 && longTip.EndsWith("...\n12 processes | 184 MB"), longTip);
                string missing = (string)tooltip.Invoke(null, new object[] { "demo", new string[0], 1, null });
                Check(missing == "demo\n1 process | N/A", missing);
                Console.WriteLine("PASS: tray process names: " + icon.Text);
                IntPtr target = Find(title);
                Thread.Sleep(300); // Allow the terminal to finish assigning its ConPTY owner.
                Check(IsWindowVisible(target), "Console was not visible before Hide");
                var hide = type.GetMethod("HideVisible", BindingFlags.Instance | BindingFlags.NonPublic);
                var show = type.GetMethod("ShowHidden", BindingFlags.Instance | BindingFlags.NonPublic);
                CheckMenu(type, context, title, false, true);
                hide.Invoke(context, null);
                Wait(delegate { return !IsWindowVisible(target); }, "Hide minimized the terminal instead of hiding it");
                CheckMenu(type, context, title, true, false);
                Check(IsWindowVisible(unrelated.Handle), "Hide affected an unrelated window");
                Check(!IsWindowVisible(hiddenHandle), "Hide showed a previously hidden unrelated window");
                // A repeated Hide must retain the original restore record.
                hide.Invoke(context, null);
                show.Invoke(context, null);
                Wait(delegate { return IsWindowVisible(target); }, "Show did not restore the console");
                CheckMenu(type, context, title, false, true);
                var focus = type.GetField("focusAttempted", BindingFlags.Instance | BindingFlags.NonPublic);
                Wait(delegate { return (bool)focus.GetValue(context); }, "Show skipped foreground activation");
                Check(!IsIconic(target), "Show restored the console as minimized");
                Check(!IsWindowVisible(hiddenHandle), "Show affected a previously hidden unrelated window");
                Console.WriteLine("PASS: real console Hide/Show, dynamic menu and heading, repeated Hide, unrelated windows");
            }
            string settings = Path.Combine(directory, title + ".json");
            Check(!File.Exists(settings), "Default settings created a file");
            File.WriteAllText(settings, "{\"startMinimized\":true,\"updatePath\":\"C:/build/demo.exe\"}");
            using (var minimized = (ApplicationContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { args[1], script, directory, new string[0], title, directory, 5000 }, null))
            using (new ConsoleLifetime(minimized, signal))
            {
                var tray = (NotifyIcon)type.GetField("tray", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(minimized);
                var option = (ToolStripMenuItem)tray.ContextMenuStrip.Items[5];
                Check(option.Checked && option.Text == "Start minimized", "Missing startup preference");
                Wait(delegate {
                    type.GetMethod("RefreshMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(minimized, null);
                    return tray.ContextMenuStrip.Items[1].Available;
                }, "Startup did not hide the console");
                tray.ContextMenuStrip.Items[1].PerformClick();
                Wait(delegate { return Find(title) != IntPtr.Zero; }, "Show after minimized startup failed");
                option.PerformClick();
                string saved = File.ReadAllText(settings);
                Check(saved.Contains("\"startMinimized\":false") && saved.Contains("C:/build/demo.exe"), "Settings lost");
                File.Delete(settings);
                option.PerformClick();
                Check(File.ReadAllText(settings).Contains("\"startMinimized\":true"), "Settings not created");
                option.PerformClick();
                Check(File.ReadAllText(settings).Contains("\"startMinimized\":false"), "Settings file removed");
                Console.WriteLine("PASS: minimized startup, Show, JSON persistence and updatePath");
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
