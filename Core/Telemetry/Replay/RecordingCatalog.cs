using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ApexHUD.Core.Diagnostics;

namespace ApexHUD.Core.Telemetry.Replay;

/// <summary>One recording in the recordings folder.</summary>
public sealed record RecordingEntry(string Path, string FileName, long SizeBytes, DateTime ModifiedUtc, RecordingMeta? Meta);

/// <summary>
/// The recordings folder: listing, size, a full scan of one file, recovery of files left unfinished by a crash and
/// deleting to the Recycle Bin. Every method does file IO: call it off the UI and telemetry threads.
/// </summary>
public static class RecordingCatalog
{
    private static bool IsOurs(string name) =>
        name.EndsWith(RecordingFormat.Extension, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(RecordingFormat.Extension + RecordingFormat.PartSuffix, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(RecordingFormat.Extension + RecordingFormat.MetaSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Bytes taken by recordings (finished, unfinished and their metadata) directly in the folder.</summary>
    public static long FolderBytes(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        foreach (var f in new DirectoryInfo(directory).EnumerateFiles())
        {
            try
            {
                if (IsOurs(f.Name)) total += f.Length;
            }
            catch (IOException) { } // deleted while enumerating: not counted
        }
        return total;
    }

    /// <summary>Finished recordings, newest first, with their metadata when present.</summary>
    public static List<RecordingEntry> List(string directory)
    {
        var list = new List<RecordingEntry>();
        if (!Directory.Exists(directory)) return list;
        foreach (var f in new DirectoryInfo(directory).EnumerateFiles("*" + RecordingFormat.Extension))
        {
            if (!f.Name.EndsWith(RecordingFormat.Extension, StringComparison.OrdinalIgnoreCase)) continue; // "*.ahtel" also matches "*.ahtelx" on Windows
            try { list.Add(new RecordingEntry(f.FullName, f.Name, f.Length, f.LastWriteTimeUtc, RecordingMeta.TryRead(f.FullName))); }
            catch (IOException) { } // deleted or renamed while listing: not listed
        }
        return list.OrderByDescending(e => e.ModifiedUtc).ToList();
    }

    /// <summary>
    /// Reads a whole recording: frame count, duration (positions exactly as playback computes them), recorded gaps,
    /// whether it has its end marker. A damaged file yields what precedes the damage (Complete = false).
    /// Null when the file cannot be read (IO error) or <paramref name="token"/> fired.
    /// </summary>
    public static RecordingMeta? Scan(string path, CancellationToken token = default)
    {
        long frames = 0, gaps = 0;
        double last = 0;
        string track = "";
        byte version = 0;
        try
        {
            using var r = RecordingReader.Open(path);
            version = r.FormatVersion;
            var clock = new PlayClock();
            while (true)
            {
                if ((frames & 1023) == 0 && token.IsCancellationRequested) return null;
                switch (r.Next())
                {
                    case RecordKind.Frame:
                        last = clock.Next(r.Seconds);
                        frames++;
                        break;
                    case RecordKind.Gap:
                        gaps += r.GapFrames;
                        break;
                    case RecordKind.Yaml:
                        if (track.Length == 0) track = TelemetryRecorder.TryTrackName(r.Yaml);
                        break;
                    case RecordKind.End:
                        return Meta(true, "");
                    case RecordKind.Truncated:
                        return Meta(false, "not finished (no end marker)");
                }
            }
        }
        catch (InvalidDataException ex)
        {
            return Meta(false, frames == 0 && version == 0 ? "not a recording: " + ex.Message : $"damaged after {frames} frames: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        RecordingMeta Meta(bool complete, string reason) => new()
        {
            FormatVersion = version,
            DurationSeconds = last,
            Frames = frames,
            DroppedFrames = gaps,
            Complete = complete,
            EndReason = reason,
            Track = track
        };
    }

    /// <summary>
    /// Finishes recordings a crash left as "*.ahtel.part": a file with frames is renamed to "*.ahtel" (it plays up to
    /// where it stops) and gets metadata marking it incomplete; a file without a single frame is deleted. Files still
    /// open in a running recorder are skipped. Returns how many were recovered.
    /// </summary>
    /// <param name="modifiedBeforeUtc">Only files last written before this time (the app passes its own start time,
    /// so a file this run's recorder is finishing — closed, about to be renamed — is never touched).</param>
    public static int RecoverIncomplete(string directory, CancellationToken token = default, DateTime? modifiedBeforeUtc = null)
    {
        if (!Directory.Exists(directory)) return 0;
        int recovered = 0;
        foreach (string part in Directory.EnumerateFiles(directory, "*" + RecordingFormat.Extension + RecordingFormat.PartSuffix).ToList())
        {
            if (token.IsCancellationRequested) break;
            try
            {
                if (modifiedBeforeUtc is { } limit && File.GetLastWriteTimeUtc(part) >= limit) continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            try
            {
                // A recorder writing this file holds it open (FileShare.Read): an exclusive open fails and it is skipped
                using (new FileStream(part, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            var meta = Scan(part, token);
            if (meta == null) continue; // unreadable now or cancelled: try again next start
            try
            {
                if (meta.Frames == 0)
                {
                    File.Delete(part);
                    Log.Info("Recorder", "Deleted an unfinished recording without any frame: " + Path.GetFileName(part));
                    continue;
                }
                string final = RecordingFileWriter.FinalNameFor(part[..^RecordingFormat.PartSuffix.Length]);
                DateTime created = File.GetCreationTimeUtc(part);
                File.Move(part, final);
                meta.StartedUtc = created;
                meta.Complete = false;
                meta.EndReason = "recovered: ApexHUD closed before the recording was finished (" + meta.EndReason + ")";
                try { meta.Write(final); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn("Recorder", "Recovered recording without metadata: " + ex.Message); }
                recovered++;
                Log.Info("Recorder", $"Recovered an unfinished recording: {Path.GetFileName(final)} ({meta.Frames} frames, {meta.DurationSeconds:0} s)");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Recorder", $"Could not recover {Path.GetFileName(part)}: {ex.Message}");
            }
        }
        return recovered;
    }

    /// <summary>Moves a recording and its metadata to the Recycle Bin (recoverable). False when the shell refused.</summary>
    public static bool MoveToRecycleBin(string path)
    {
        if (!Environment.Is64BitProcess)
        {
            // SHFILEOPSTRUCT is byte-packed in 32-bit Windows; the declaration below is the 64-bit layout (the app ships x64)
            Log.Warn("Recorder", "Moving to the Recycle Bin needs the 64-bit app");
            return false;
        }
        var files = new List<string> { Path.GetFullPath(path) };
        string meta = RecordingMeta.PathFor(path);
        if (File.Exists(meta)) files.Add(Path.GetFullPath(meta));
        var op = new Shell.SHFILEOPSTRUCT
        {
            wFunc = Shell.FO_DELETE,
            pFrom = string.Join('\0', files) + "\0\0",
            fFlags = Shell.FOF_ALLOWUNDO | Shell.FOF_NOCONFIRMATION | Shell.FOF_SILENT | Shell.FOF_NOERRORUI
        };
        int rc = Shell.SHFileOperation(ref op);
        if (rc != 0 || op.fAnyOperationsAborted)
        {
            Log.Warn("Recorder", $"Moving a recording to the Recycle Bin failed (shell code 0x{rc:X})");
            return false;
        }
        return !File.Exists(path);
    }

    private static class Shell
    {
        public const uint FO_DELETE = 3;
        public const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string? pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string? lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
    }
}
