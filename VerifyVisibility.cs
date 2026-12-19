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

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string directory = args[2];
            Directory.CreateDirectory(directory);
            string title = "NodeLauncher-Visibility-" + Guid.NewGuid().ToString("N");
            string script = Path.Combine(directory, "index.js");
            File.WriteAllText(script,
                "require('child_process').spawnSync(process.env.ComSpec, ['/d','/s','/c','\"start \"\" /wait cmd.exe /d /c \"title " + title + " & pause\"\"'], {windowsHide:true,windowsVerbatimArguments:true});");
            var assembly = Assembly.LoadFrom(args[0]);
            var type = assembly.GetType("Launcher+Supervisor", true);
            var context = (ApplicationContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { args[1], script, directory, new string[0], title, directory, 5000 }, null);
            using (context)
            using (var unrelated = new Form())
            using (var previouslyHidden = new Form())
            {
                unrelated.Text = "Unrelated test window";
                unrelated.Show();
                IntPtr hiddenHandle = previouslyHidden.Handle;
                Wait(delegate { return Find(title) != IntPtr.Zero; }, "No visible console window");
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
                Check(!IsIconic(target), "Show restored the console as minimized");
                Check(!IsWindowVisible(hiddenHandle), "Show affected a previously hidden unrelated window");
                Console.WriteLine("PASS: real console Hide/Show, dynamic menu and heading, repeated Hide, unrelated windows");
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
