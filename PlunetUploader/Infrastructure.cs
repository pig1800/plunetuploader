using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PlunetUploader;

public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\PlunetUploader (override with env PLUNETUPLOADER_HOME, used by tests).</summary>
    public static string Home
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("PLUNETUPLOADER_HOME");
            var dir = !string.IsNullOrEmpty(env) ? env
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlunetUploader");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LogFile => Path.Combine(Home, "app.log");
    public static string DebugDir => Path.Combine(Home, "plunet");
    public static string SettingsFile => Path.Combine(Home, "settings.json");
}

public static class Log
{
    static readonly object Gate = new();

    public static void Info(string msg) => Write("INFO", msg);
    public static void Error(string msg, Exception? e = null) => Write("ERROR", e == null ? msg : $"{msg}: {e}");

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                var f = AppPaths.LogFile;
                if (File.Exists(f) && new FileInfo(f).Length > 5_000_000) File.Move(f, f + ".old", true);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {msg}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break the app */ }
    }
}

public sealed class Settings
{
    public string Url { get; set; } = "https://plunet.successglo.com";
    public string User { get; set; } = "";
    public bool Remember { get; set; }
    public string ProtectedPassword { get; set; } = "";
    public string LastTab { get; set; } = "";
    public int[]? WindowBounds { get; set; }
    public bool Maximized { get; set; }
    public int MainSplit { get; set; }
    public int BottomSplit { get; set; }
    public string LastDir { get; set; } = "";

    public static Settings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new Settings();
        }
        catch (Exception e) { Log.Error("settings could not be read", e); }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(AppPaths.SettingsFile,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { Log.Error("settings could not be saved", e); }
    }

    /// <summary>Decrypted password - NEVER serialised (only ProtectedPassword is stored).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Password
    {
        get
        {
            if (!Remember || ProtectedPassword == "") return "";
            try { return Dpapi.Unprotect(ProtectedPassword); }
            catch (Exception e)
            {
                Log.Error("stored password could not be decrypted", e);
                return "";
            }
        }
        set => ProtectedPassword = Remember && value != "" ? Dpapi.Protect(value) : "";
    }
}

/// <summary>Windows DPAPI (CryptProtectData) - encrypts for the current Windows user. No NuGet package needed.</summary>
public static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob dataIn, string? description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, ref Blob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, ref Blob entropy, IntPtr reserved,
        IntPtr prompt, int flags, ref Blob dataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr mem);

    static readonly byte[] Entropy = "plunetupload-v1"u8.ToArray();


    static byte[] Run(byte[] input, bool protect)
    {
        var hIn = GCHandle.Alloc(input, GCHandleType.Pinned);
        var hEnt = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        try
        {
            var bin = new Blob { Size = input.Length, Data = hIn.AddrOfPinnedObject() };
            var ent = new Blob { Size = Entropy.Length, Data = hEnt.AddrOfPinnedObject() };
            var bout = new Blob();
            bool ok = protect
                ? CryptProtectData(ref bin, null, ref ent, IntPtr.Zero, IntPtr.Zero, 1, ref bout)
                : CryptUnprotectData(ref bin, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, 1, ref bout);
            if (!ok) throw new InvalidOperationException($"DPAPI failed ({Marshal.GetLastWin32Error()})");
            try
            {
                var res = new byte[bout.Size];
                Marshal.Copy(bout.Data, res, 0, bout.Size);
                return res;
            }
            finally { LocalFree(bout.Data); }
        }
        finally
        {
            hIn.Free();
            hEnt.Free();
        }
    }

    public static string Protect(string text) => Convert.ToBase64String(Run(Encoding.UTF8.GetBytes(text), true));
    public static string Unprotect(string b64) => Encoding.UTF8.GetString(Run(Convert.FromBase64String(b64), false));
}

/// <summary>Runs async work strictly one item at a time, in submission order (Plunet keeps per-session state).</summary>
public sealed class SerialQueue
{
    readonly object gate = new();
    Task tail = Task.CompletedTask;
    int pending;

    public int Pending => Volatile.Read(ref pending);

    public Task<T> Run<T>(Func<Task<T>> work, Action? onStart = null)
    {
        lock (gate)
        {
            Interlocked.Increment(ref pending);
            var sync = SynchronizationContext.Current;
            var task = tail.ContinueWith(async _ =>
            {
                if (onStart != null)
                {
                    if (sync != null) sync.Post(_ => onStart(), null);
                    else onStart();
                }
                try { return await work().ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref pending); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            tail = task.ContinueWith(_ => { }, TaskScheduler.Default);
            return task;
        }
    }

    public Task Run(Func<Task> work, Action? onStart = null) =>
        Run(async () =>
        {
            await work().ConfigureAwait(false);
            return true;
        }, onStart);
}
