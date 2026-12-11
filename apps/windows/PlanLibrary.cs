using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using uniffi.trainpane;

namespace Trainpane;

/// <summary>
/// Plans on disk, in the config folder's <c>workouts</c>. Parsing, validation, the cursor
/// and ERG decisions live in the Rust core; this is only where the files are.
/// </summary>
static class PlanLibrary
{
    public static string Directory => Path.Combine(AppPaths.Config, "workouts");

    /// <summary>The FTP a .zwo plan's percentages are taken from, in settings; 0 until set or an FTP test fills it in.</summary>
    public const string FtpKey = "ftpWatts";

    public static bool IsZwo(string path) => Path.GetExtension(path).Equals(".zwo", StringComparison.OrdinalIgnoreCase);

    /// <summary>Files only — a plan is validated when it is started, so one bad file never hides the rest. <paramref name="zwo"/> adds Zwift files, which ride but can't be edited.</summary>
    public static string[] List(bool zwo = false)
    {
        try
        {
            return System.IO.Directory.Exists(Directory)
                ? System.IO.Directory.GetFiles(Directory)
                    .Where(path => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) || (zwo && IsZwo(path)))
                    .Where(path => !Path.GetFileName(path).StartsWith('.'))
                    .OrderBy(Path.GetFileName, StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <exception cref="PlanException">The file is unreadable or not a valid plan.</exception>
    public static WorkoutPlan Load(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch
        {
            SessionLog.Shared.Warn("plan", $"Cannot read {path}");
            throw new PlanException.Invalid($"Cannot read {Path.GetFileName(path)}");
        }
        // An unnamed plan is labelled by its file, which is what the Workout list shows.
        var name = Path.GetFileNameWithoutExtension(path);
        if (IsZwo(path))
        {
            var ftp = Settings.GetInt(FtpKey);
            return WorkoutPlan.FromZwo(json, name, ftp > 0 ? (double)ftp : null);
        }
        return WorkoutPlan.FromJson(json, name);
    }

    /// <summary>To the Recycle Bin, so a slip can be undone from Explorer.</summary>
    /// <exception cref="IOException">The shell could not move the file.</exception>
    public static void Recycle(string path)
    {
        var operation = new ShellFileOperation
        {
            Func = 3, // FO_DELETE
            From = Path.GetFullPath(path) + "\0\0",
            // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI: the app has
            // already asked.
            Flags = 0x40 | 0x10 | 0x04 | 0x400,
        };
        var result = SHFileOperation(ref operation);
        if (result != 0 || operation.AnyOperationsAborted || File.Exists(path))
            throw new IOException($"Cannot move {Path.GetFileName(path)} to the Recycle Bin (shell error {result}).");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileOperation
    {
        public IntPtr Window;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref ShellFileOperation operation);
}
