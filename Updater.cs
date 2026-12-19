using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static class Updater
{
    const string Repository = "kucharskill/MicroLauncher";
    const string Asset = "micro-launcher.exe";
    const int Limit = 32 * 1024 * 1024;
    static readonly object Swap = new object();
    static bool stopping;

    public static void Start(string exe)
    {
        ThreadPool.QueueUserWorkItem(delegate {
            try { Check(exe); }
            catch (Exception) { /* Offline, locked or invalid updates must not block startup. */ }
        });
    }

    public static void Stop()
    {
        lock (Swap) stopping = true;
    }

    sealed class Release { public AssetInfo[] assets { get; set; } }
    sealed class AssetInfo { public string name { get; set; } public string digest { get; set; } public string browser_download_url { get; set; } }
    sealed class Settings { public string updatePath { get; set; } }

    static string Digest(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var hash = SHA256.Create())
            return "sha256:" + BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    static void Download(string url, Stream target, int limit)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.UserAgent = "MicroLauncher";
        request.Timeout = request.ReadWriteTimeout = 15000;
        using (var response = request.GetResponse())
        using (var input = response.GetResponseStream())
        {
            if (response.ResponseUri.Scheme != "https") throw new InvalidDataException();
            byte[] buffer = new byte[16384];
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                limit -= count;
                if (limit < 0) throw new InvalidDataException();
                target.Write(buffer, 0, count);
            }
        }
    }

    static void Check(string exe)
    {
        var json = new JavaScriptSerializer();
        string config = Path.ChangeExtension(exe, ".json");
        string source = File.Exists(config) ? json.Deserialize<Settings>(File.ReadAllText(config)).updatePath : null;
        string directory = Path.Combine(Path.GetTempPath(), "MicroLauncher");
        Directory.CreateDirectory(directory);
        string marker = Path.Combine(directory, Launcher.PathKey(exe) + ".update");
        using (var guard = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (string old in Directory.GetFiles(Path.GetDirectoryName(exe), Path.GetFileName(exe) + ".*.previous"))
            {
                Guid id;
                if (Guid.TryParseExact(Path.GetExtension(Path.GetFileNameWithoutExtension(old)).TrimStart('.'), "N", out id))
                    try { File.Delete(old); } catch (IOException) { }
            }
            string backup = exe + "." + Guid.NewGuid().ToString("N") + ".previous";
            string expected;
            if (source != null)
            {
                if (source.Length < 3 || source[1] != ':' || (source[2] != '\\' && source[2] != '/')) return;
                var file = new FileInfo(source);
                if (!file.Exists || file.Length == 0 || file.Length > Limit) return;
                expected = Digest(source);
            }
            else
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromMinutes(10)) return;
                guard.Position = 0;
                guard.WriteByte(1);
                guard.Flush(true);
                using (var data = new MemoryStream())
                {
                    Download("https://api.github.com/repos/" + Repository + "/releases/latest", data, 2097152);
                    var release = json.Deserialize<Release>(Encoding.UTF8.GetString(data.ToArray()));
                    var asset = release.assets.Single(a => a.name == Asset);
                    expected = asset.digest;
                    source = asset.browser_download_url;
                    if (expected == null || !expected.StartsWith("sha256:") || expected.Length != 71 ||
                        !source.StartsWith("https://github.com/" + Repository + "/releases/download/", StringComparison.Ordinal)) return;
                }
            }
            if (Digest(exe) == expected) return;
            string temp = exe + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                if (source.StartsWith("https://", StringComparison.Ordinal))
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    {
                        Download(source, output, Limit);
                        output.Flush(true);
                    }
                }
                else File.Copy(source, temp);
                if (Digest(temp) != expected || AssemblyName.GetAssemblyName(temp).Name != "micro-launcher") return;
                lock (Swap)
                {
                    if (stopping) return;
                    File.Move(exe, backup);
                    try { File.Move(temp, exe); }
                    catch { File.Move(backup, exe); throw; }
                }
            }
            finally { File.Delete(temp); }
        }
    }
}
