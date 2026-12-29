// DupeCleaner - finds identical files across two folders and removes the copies you don't prefer.
// Builds with the C# 5 compiler included in Windows (see build.cmd).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("DupeCleaner")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace DupeCleaner
{
    public enum KeepRule { Oldest, Newest, FolderA, FolderB }
    public enum CleanupMode { Recycle, MoveToFolder, Permanent }

    public sealed class Entry
    {
        public string Path;
        public int Side;            // 0 = folder A, 1 = folder B
        public long Size;
        public long Created, Modified;  // FILETIME, UTC
        public uint Volume;
        public ulong FileId;
        public string Key;          // hash (sample hash first, then full hash)
        public bool FullyHashed;
        public bool Remove;
        public Group Group;
    }

    public sealed class Group { public List<Entry> Files; public bool Shade; }

    public sealed class ScanResult
    {
        public string RootA, RootB;
        public bool WithinFolders;
        public List<Group> Groups = new List<Group>();
        public List<string> Problems = new List<string>();
        public int FileCount, CloudSkipped;
        public TimeSpan Elapsed;
    }

    public sealed class Progress
    {
        public volatile string Stage = "";
        public int Files;
        public long Done, Total;
    }

    // ------------------------------------------------------------------ Scanning

    public static class Scanner
    {
        const int SampleBlock = 16 * 1024;
        const int WholeReadLimit = 128 * 1024;   // files up to this size are hashed whole straight away
        const int BufferSize = 1024 * 1024;

        public static string Normalize(string p)
        {
            p = Path.GetFullPath(p.Trim().Trim('"'));
            return p.Length > 3 ? p.TrimEnd('\\') : p;
        }

        public static bool Overlaps(string a, string b)
        {
            string x = a.TrimEnd('\\') + "\\", y = b.TrimEnd('\\') + "\\";
            return x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase);
        }

        public static ScanResult Scan(string rootA, string rootB, bool within, Progress pr, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var res = new ScanResult { RootA = Normalize(rootA), RootB = Normalize(rootB), WithinFolders = within };
            if (Overlaps(res.RootA, res.RootB))
                throw new ArgumentException("The two folders must be separate: one can't be the same as, or inside, the other.");
            var problems = new ConcurrentQueue<string>();

            // 1. List files. Size and dates come with the directory listing, so nothing is opened yet.
            pr.Stage = "Listing files";
            var lists = new[] { new List<Entry>(), new List<Entry>() };
            var cloud = new int[2];
            Parallel.Invoke(
                () => List(res.RootA, 0, lists[0], ref cloud[0], problems, pr, ct),
                () => List(res.RootB, 1, lists[1], ref cloud[1], problems, pr, ct));
            ct.ThrowIfCancellationRequested();
            res.FileCount = lists[0].Count + lists[1].Count;
            res.CloudSkipped = cloud[0] + cloud[1];

            // 2. Only files sharing a size can be identical.
            var buckets = Candidates(lists[0].Concat(lists[1]).GroupBy(e => e.Size), within);

            // 3. Hash the start and end of each candidate, which rules out most same-size files cheaply.
            var files = buckets.SelectMany(b => b).ToList();
            pr.Stage = "Quick check";
            pr.Total = files.Sum(e => SampleCost(e)); pr.Done = 0;
            HashAll(files, false, res, problems, pr, ct);
            buckets = Candidates(files.Where(e => e.Key != null).GroupBy(e => e.Size + e.Key), within);

            // 4. Hash full contents of whatever still matches.
            files = buckets.SelectMany(b => b).Where(e => !e.FullyHashed).ToList();
            pr.Stage = "Comparing full contents";
            pr.Done = 0; pr.Total = files.Sum(e => e.Size);
            HashAll(files, true, res, problems, pr, ct);

            foreach (var g in Candidates(buckets.SelectMany(b => b).Where(e => e.Key != null).GroupBy(e => e.Size + e.Key), within))
            {
                // The same physical file seen through two paths (hard link, mapped drive) is not a second copy.
                var seen = new HashSet<string>();
                var distinct = g.Where(e => e.FileId == 0 || seen.Add(e.Volume + ":" + e.FileId)).ToList();
                if (!Qualifies(distinct, within)) continue;
                var grp = new Group { Files = distinct };
                foreach (var e in distinct) e.Group = grp;
                res.Groups.Add(grp);
            }
            res.Groups = res.Groups.OrderByDescending(g => g.Files[0].Size * (g.Files.Count - 1))
                                   .ThenBy(g => g.Files[0].Path, StringComparer.OrdinalIgnoreCase).ToList();
            res.Problems = problems.ToList();
            res.Elapsed = sw.Elapsed;
            return res;
        }

        public static bool Qualifies(List<Entry> g, bool within)
        {
            return g.Count > 1 && (within || (g.Any(e => e.Side == 0) && g.Any(e => e.Side == 1)));
        }

        static List<List<Entry>> Candidates<T>(IEnumerable<IGrouping<T, Entry>> groups, bool within)
        {
            return groups.Select(g => g.ToList()).Where(l => Qualifies(l, within)).ToList();
        }

        static void List(string root, int side, List<Entry> into, ref int cloud, ConcurrentQueue<string> problems, Progress pr, CancellationToken ct)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = stack.Pop();
                string prefix = dir.EndsWith("\\") ? dir : dir + "\\";
                Native.WIN32_FIND_DATA d;
                using (var h = Native.FindFirstFileEx(Native.Long(prefix + "*"), 1, out d, 0, IntPtr.Zero, 2))
                {
                    if (h.IsInvalid)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 2) problems.Enqueue(dir + " - " + new Win32Exception(err).Message);
                        continue;
                    }
                    do
                    {
                        if (d.cFileName == "." || d.cFileName == "..") continue;
                        bool system = (d.dwFileAttributes & 4) != 0;
                        // Symlinks and junctions point somewhere else: never follow or remove them.
                        bool link = (d.dwFileAttributes & 0x400) != 0 && (d.dwReserved0 & 0x20000000) != 0;
                        if (link) continue;
                        if ((d.dwFileAttributes & 0x10) != 0)
                        {
                            bool hidden = (d.dwFileAttributes & 2) != 0;
                            if (!(system && hidden)) stack.Push(prefix + d.cFileName);
                            continue;
                        }
                        long size = ((long)d.nFileSizeHigh << 32) | d.nFileSizeLow;
                        if (system || size == 0) continue;
                        // Online-only (OneDrive etc.): reading would trigger a download.
                        if ((d.dwFileAttributes & (0x1000 | 0x40000 | 0x400000)) != 0) { cloud++; continue; }
                        into.Add(new Entry { Path = prefix + d.cFileName, Side = side, Size = size, Created = d.ftCreationTime, Modified = d.ftLastWriteTime });
                        Interlocked.Increment(ref pr.Files);
                    } while (Native.FindNextFile(h, out d));
                    int end = Marshal.GetLastWin32Error();
                    if (end != 18) problems.Enqueue(dir + " - " + new Win32Exception(end).Message);
                }
            }
        }

        static long SampleCost(Entry e) { return e.Size <= WholeReadLimit ? e.Size : 2 * SampleBlock; }

        // Each drive gets its own worker pool: many workers on SSDs, one on spinning disks to avoid seeking.
        static void HashAll(List<Entry> files, bool full, ScanResult res, ConcurrentQueue<string> problems, Progress pr, CancellationToken ct)
        {
            var jobs = files.GroupBy(e => Path.GetPathRoot(e.Side == 0 ? res.RootA : res.RootB).ToUpperInvariant()).Select(g => (Action)(() =>
            {
                int workers = Native.SuggestedWorkers(g.Key);
                var ordered = workers > 1 && full ? g.OrderByDescending(e => e.Size) : g.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase);
                Parallel.ForEach(
                    Partitioner.Create(ordered, EnumerablePartitionerOptions.NoBuffering),
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
                    () => new Worker(),
                    (e, state, w) => { HashOne(e, full, w, problems, pr, ct); return w; },
                    w => w.Dispose());
            })).ToArray();
            try { if (jobs.Length > 0) Parallel.Invoke(jobs); }
            catch (AggregateException) { ct.ThrowIfCancellationRequested(); throw; }
            ct.ThrowIfCancellationRequested();
        }

        sealed class Worker : IDisposable
        {
            public readonly byte[] Buffer = new byte[BufferSize];
            public readonly SHA256 Sha = new SHA256Cng();   // Windows' native, hardware-accelerated SHA-256
            public void Dispose() { Sha.Dispose(); }
        }

        static void HashOne(Entry e, bool full, Worker w, ConcurrentQueue<string> problems, Progress pr, CancellationToken ct)
        {
            e.Key = null;
            try
            {
                using (var h = Native.OpenRead(e.Path))
                {
                    var info = Native.Info(h);
                    if (info.Size != e.Size || (full && info.LastWrite != e.Modified && e.FileId != 0))
                        throw new IOException("changed during the scan");
                    e.Created = info.Creation; e.Modified = info.LastWrite;
                    e.Volume = info.Volume; e.FileId = info.Index;

                    using (var fs = new FileStream(h, FileAccess.Read, 1, false))
                    {
                        w.Sha.Initialize();
                        if (full || e.Size <= WholeReadLimit)
                        {
                            long left = e.Size;
                            while (left > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                int n = fs.Read(w.Buffer, 0, (int)Math.Min(left, BufferSize));
                                if (n == 0) throw new EndOfStreamException();
                                w.Sha.TransformBlock(w.Buffer, 0, n, null, 0);
                                left -= n;
                                Interlocked.Add(ref pr.Done, n);
                            }
                            w.Sha.TransformFinalBlock(w.Buffer, 0, 0);
                            e.Key = "F" + Convert.ToBase64String(w.Sha.Hash);
                            e.FullyHashed = true;
                        }
                        else
                        {
                            ReadExact(fs, w.Buffer, 0, SampleBlock);
                            fs.Seek(e.Size - SampleBlock, SeekOrigin.Begin);
                            ReadExact(fs, w.Buffer, SampleBlock, SampleBlock);
                            e.Key = "S" + Convert.ToBase64String(w.Sha.ComputeHash(w.Buffer, 0, 2 * SampleBlock));
                            Interlocked.Add(ref pr.Done, 2 * SampleBlock);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { e.Key = null; problems.Enqueue(e.Path + " - " + ex.Message); }
        }

        static void ReadExact(Stream s, byte[] b, int off, int count)
        {
            while (count > 0)
            {
                int n = s.Read(b, off, count);
                if (n == 0) throw new EndOfStreamException();
                off += n; count -= n;
            }
        }

        // Decide which file of each group stays.
        public static void ApplyRule(ScanResult res, KeepRule rule)
        {
            foreach (var g in res.Groups)
            {
                Entry keep = g.Files[0];
                foreach (var e in g.Files) if (Better(e, keep, rule)) keep = e;
                // When only comparing A with B, extra copies on the keeper's own side are left alone.
                foreach (var e in g.Files) e.Remove = e != keep && (res.WithinFolders || e.Side != keep.Side);
            }
        }

        static bool Better(Entry x, Entry y, KeepRule rule)
        {
            if (rule == KeepRule.FolderA && x.Side != y.Side) return x.Side == 0;
            if (rule == KeepRule.FolderB && x.Side != y.Side) return x.Side == 1;
            int sign = rule == KeepRule.Newest ? -1 : 1;
            int c = x.Created.CompareTo(y.Created) * sign;
            if (c == 0) c = x.Modified.CompareTo(y.Modified) * sign;
            if (c == 0) c = x.Side.CompareTo(y.Side);
            if (c == 0) c = string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
            return c < 0;
        }
    }

    // ------------------------------------------------------------------ Cleanup

    public sealed class CleanupResult
    {
        public HashSet<Entry> Removed = new HashSet<Entry>();
        public List<string> Problems = new List<string>();
        public long Bytes;
        public bool Cancelled;
    }

    public static class Cleaner
    {
        // Must run on an STA thread (the shell needs it for the Recycle Bin).
        public static CleanupResult Run(ScanResult scan, CleanupMode mode, string moveTo, bool removeEmpty, IntPtr owner, Progress pr, CancellationToken ct)
        {
            var r = new CleanupResult();
            pr.Stage = "Cleaning up"; pr.Done = 0;
            pr.Total = scan.Groups.Sum(g => (long)g.Files.Count(e => e.Remove));
            var batch = new List<Entry>();
            foreach (var g in scan.Groups)
            {
                if (ct.IsCancellationRequested) { r.Cancelled = true; break; }
                var victims = g.Files.Where(e => e.Remove).ToList();
                if (victims.Count == 0) continue;
                // Never remove anything unless a kept copy is still there and unchanged since it was hashed.
                if (!g.Files.Any(e => !e.Remove && Unchanged(e)))
                {
                    foreach (var v in victims) r.Problems.Add(v.Path + " - left alone: no unchanged copy is being kept");
                    pr.Done += victims.Count;
                    continue;
                }
                foreach (var v in victims)
                {
                    if (!Unchanged(v)) { r.Problems.Add(v.Path + " - left alone: changed, missing or in use since the scan"); pr.Done++; continue; }
                    if (mode == CleanupMode.Recycle) { batch.Add(v); continue; }
                    int err = mode == CleanupMode.Permanent ? Delete(v.Path) : Move(v, scan, moveTo);
                    if (err == 0) Ok(r, v); else r.Problems.Add(v.Path + " - " + new Win32Exception(err).Message);
                    pr.Done++;
                }
                if (batch.Count >= 100 && !Recycle(batch, owner, r, pr)) { r.Cancelled = true; break; }
            }
            if (batch.Count > 0 && !r.Cancelled && !Recycle(batch, owner, r, pr)) r.Cancelled = true;

            if (removeEmpty)
                foreach (var e in r.Removed)
                {
                    string root = e.Side == 0 ? scan.RootA : scan.RootB;
                    string dir = Path.GetDirectoryName(e.Path);
                    // RemoveDirectory only succeeds on empty folders, so this stops at the first one in use.
                    while (dir != null && dir.Length > root.Length && Native.RemoveDirectory(Native.Long(dir))) dir = Path.GetDirectoryName(dir);
                }
            return r;
        }

        static void Ok(CleanupResult r, Entry e) { r.Removed.Add(e); r.Bytes += e.Size; }

        static bool Unchanged(Entry e)
        {
            try
            {
                using (var h = Native.OpenRead(e.Path))
                {
                    var i = Native.Info(h);
                    return i.Size == e.Size && i.LastWrite == e.Modified && i.Volume == e.Volume && i.Index == e.FileId;
                }
            }
            catch (Win32Exception) { return false; }
        }

        static int Delete(string path)
        {
            string p = Native.Long(path);
            if (Native.DeleteFile(p)) return 0;
            int err = Marshal.GetLastWin32Error();
            uint a = Native.GetFileAttributes(p);
            if (err != 5 || a == 0xFFFFFFFF || (a & 1) == 0) return err;
            Native.SetFileAttributes(p, a & ~1u);          // read-only: clear and retry
            if (Native.DeleteFile(p)) return 0;
            err = Marshal.GetLastWin32Error();
            Native.SetFileAttributes(p, a);
            return err;
        }

        static int Move(Entry e, ScanResult scan, string moveTo)
        {
            string root = e.Side == 0 ? scan.RootA : scan.RootB;
            string dest = Path.Combine(moveTo, e.Side == 0 ? "Folder A" : "Folder B", e.Path.Substring(root.Length).TrimStart('\\'));
            string dir = Path.GetDirectoryName(dest), stem = Path.GetFileNameWithoutExtension(dest), ext = Path.GetExtension(dest);
            try { Directory.CreateDirectory(Native.Long(dir)); }
            catch (Exception ex) { int c = Marshal.GetHRForException(ex) & 0xFFFF; return c == 0 ? 5 : c; }
            for (int n = 2; ; n++)
            {
                // 2 = allow copying to another drive, 8 = wait until written. Never overwrites.
                if (Native.MoveFileEx(Native.Long(e.Path), Native.Long(dest), 2 | 8)) return 0;
                int err = Marshal.GetLastWin32Error();
                if (err != 80 && err != 183) return err;
                dest = Path.Combine(dir, stem + " (" + n + ")" + ext);
            }
        }

        // Returns false if the user cancelled.
        static bool Recycle(List<Entry> batch, IntPtr owner, CleanupResult r, Progress pr)
        {
            bool go = true;
            int code = Native.Recycle(batch.Select(e => e.Path), owner);
            foreach (var e in batch)
            {
                if (go && code != 0 && Exists(e))
                {
                    if (code == 1223 || code == 0x75) go = false;
                    else
                    {
                        // One bad file can stop a batch, so retry the leftovers one by one.
                        int c = Native.Recycle(new[] { e.Path }, owner);
                        if (c == 1223 || c == 0x75) go = false;
                    }
                }
                if (!Exists(e)) Ok(r, e);
                else r.Problems.Add(e.Path + " - could not be moved to the Recycle Bin");
                pr.Done++;
            }
            batch.Clear();
            return go;
        }

        static bool Exists(Entry e) { return Native.GetFileAttributes(Native.Long(e.Path)) != 0xFFFFFFFF; }
    }

    // ------------------------------------------------------------------ Windows API

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        public struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public long ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint Attributes;
            public long Creation, LastAccess, LastWrite;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        public struct FileInfoEx { public long Size, Creation, LastWrite; public uint Volume; public ulong Index; }

        public sealed class FindHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            FindHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern FindHandle FindFirstFileEx(string name, int level, out WIN32_FIND_DATA data, int op, IntPtr filter, int flags);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool FindNextFile(FindHandle h, out WIN32_FIND_DATA data);
        [DllImport("kernel32")] static extern bool FindClose(IntPtr h);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool DeleteFile(string p);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool RemoveDirectory(string p);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool MoveFileEx(string a, string b, int flags);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern uint GetFileAttributes(string p);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetFileAttributes(string p, uint a);
        [DllImport("kernel32", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, int[] input, int inSize, byte[] output, int outSize, out int returned, IntPtr ov);

        // \\?\ form, so paths longer than 260 characters work.
        public static string Long(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            return p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }

        public static SafeFileHandle OpenRead(string path)
        {
            // Share read+delete but not write: a file being written to is reported rather than half-hashed.
            var h = CreateFile(Long(path), 0x80000000, 1 | 4, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero);
            if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            return h;
        }

        public static FileInfoEx Info(SafeFileHandle h)
        {
            BY_HANDLE_FILE_INFORMATION i;
            if (!GetFileInformationByHandle(h, out i)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new FileInfoEx
            {
                Size = ((long)i.SizeHigh << 32) | i.SizeLow, Creation = i.Creation, LastWrite = i.LastWrite,
                Volume = i.Volume, Index = ((ulong)i.IndexHigh << 32) | i.IndexLow
            };
        }

        public static int SuggestedWorkers(string root)
        {
            if (root.StartsWith(@"\\")) return 4;
            try
            {
                if (new DriveInfo(root).DriveType == DriveType.Network) return 4;
                using (var h = CreateFile(@"\\.\" + root.TrimEnd('\\'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    int n; var o = new byte[12];
                    // StorageDeviceSeekPenaltyProperty: tells spinning disks from SSDs.
                    if (!h.IsInvalid && DeviceIoControl(h, 0x2D1400, new[] { 7, 0, 0 }, 12, o, 12, out n, IntPtr.Zero))
                        return o[8] != 0 ? 1 : Math.Min(Environment.ProcessorCount, 16);
                }
            }
            catch (Exception) { }
            return 2;
        }

        public static bool HasRecycleBin(string path)
        {
            try { return !path.StartsWith(@"\\") && new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Fixed; }
            catch (Exception) { return false; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd; public uint wFunc; public string pFrom, pTo; public ushort fFlags;
            public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle;
        }
        [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        public static int Recycle(IEnumerable<string> paths, IntPtr owner)
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = owner, wFunc = 3, pFrom = string.Join("\0", paths) + "\0\0",
                // SILENT | NOCONFIRMATION | ALLOWUNDO | NOERRORUI | WANTNUKEWARNING (ask if it can't be recycled)
                fFlags = 0x4 | 0x10 | 0x40 | 0x400 | 0x4000
            };
            int rc = SHFileOperation(ref op);
            return rc == 0 && op.fAnyOperationsAborted ? 1223 : rc;
        }

        // Modern folder picker
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialog { }
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
            void SetOptions(uint o); void GetOptions(out uint o);
            void SetDefaultFolder(); void SetFolder(IShellItem i); void GetFolder(); void GetCurrentSelection();
            void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string t);
            void SetOkButtonLabel(); void SetFileNameLabel();
            void GetResult(out IShellItem i);
        }
        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }
        [DllImport("shell32", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string p, IntPtr bc, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out IShellItem item);

        public static string PickFolder(IntPtr owner, string title, string start)
        {
            var d = (IFileDialog)new FileOpenDialog();
            uint o; d.GetOptions(out o);
            d.SetOptions(o | 0x20 | 0x40);   // folders, file system only
            d.SetTitle(title);
            IShellItem item;
            if (Directory.Exists(start))
                try { SHCreateItemFromParsingName(start, IntPtr.Zero, typeof(IShellItem).GUID, out item); d.SetFolder(item); } catch (Exception) { }
            if (d.Show(owner) != 0) return null;
            string path;
            d.GetResult(out item);
            item.GetDisplayName(0x80058000, out path);
            return path;
        }
    }

    // ------------------------------------------------------------------ Window

    public sealed class MainForm : Form
    {
        readonly TextBox txtA = new TextBox(), txtB = new TextBox();
        readonly Button btnA = Btn("Browse…"), btnB = Btn("Browse…"), btnScan = Btn("Scan"), btnClean = Btn("Clean up"), btnProblems = Btn("Skipped files…");
        readonly CheckBox chkWithin = new CheckBox { Text = "Also match duplicates inside the same folder", AutoSize = true, Anchor = AnchorStyles.Left };
        readonly CheckBox chkEmpty = new CheckBox { Text = "Remove folders left empty", AutoSize = true, Anchor = AnchorStyles.Left };
        readonly RadioButton[] rules =
        {
            Radio("Oldest created"), Radio("Newest created"), Radio("Copy in Folder A"), Radio("Copy in Folder B")
        };
        readonly ComboBox cmbMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left };
        readonly DataGridView grid = new DataGridView();
        readonly Label lblStatus = new Label { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        readonly ProgressBar bar = new ProgressBar { Dock = DockStyle.Fill, Visible = false };
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 100 };
        readonly float scale;

        List<Entry> rows = new List<Entry>();
        ScanResult result;
        Progress progress;
        CancellationTokenSource cts;
        List<string> problems = new List<string>();
        bool closing;

        static Button Btn(string t) { return new Button { Text = t, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 2, 8, 2), Anchor = AnchorStyles.Left | AnchorStyles.Right }; }
        static RadioButton Radio(string t) { return new RadioButton { Text = t, AutoSize = true, Anchor = AnchorStyles.Left }; }
        static Label Lbl(string t) { return new Label { Text = t, AutoSize = true, Anchor = AnchorStyles.Left }; }

        public MainForm(string[] args)
        {
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = "DupeCleaner";
            Font = new Font("Segoe UI", 9f);
            ClientSize = new Size(S(1080), S(680));
            MinimumSize = new Size(S(820), S(460));
            StartPosition = FormStartPosition.CenterScreen;

            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(S(10), S(10), S(10), S(4)) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            AddFolderRow(top, 0, "Folder A", txtA, btnA);
            AddFolderRow(top, 1, "Folder B", txtB, btnB);
            top.Controls.Add(chkWithin, 1, 2);
            top.Controls.Add(btnScan, 2, 2);
            top.Controls.Add(Lbl("Keep"), 0, 3);
            var ruleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left };
            ruleRow.Controls.AddRange(rules);
            top.Controls.Add(ruleRow, 1, 3);
            top.SetColumnSpan(ruleRow, 2);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 6, Padding = new Padding(S(10), S(6), S(10), S(8)) };
            for (int i = 0; i < 6; i++) bottom.ColumnStyles.Add(i == 3 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            cmbMode.Items.AddRange(new object[] { "Move to Recycle Bin", "Move to another folder…", "Delete permanently" });
            cmbMode.SelectedIndex = 0;
            cmbMode.Width = S(190);
            bottom.Controls.Add(Lbl("Ticked files:"), 0, 0);
            bottom.Controls.Add(cmbMode, 1, 0);
            bottom.Controls.Add(chkEmpty, 2, 0);
            bottom.Controls.Add(btnProblems, 4, 0);
            bottom.Controls.Add(btnClean, 5, 0);
            var statusRow = new TableLayoutPanel { Dock = DockStyle.Fill, Height = S(26), ColumnCount = 2, Margin = Padding.Empty };
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
            statusRow.Controls.Add(lblStatus, 0, 0);
            statusRow.Controls.Add(bar, 1, 0);
            bottom.Controls.Add(statusRow, 0, 1);
            bottom.SetColumnSpan(statusRow, 6);

            SetupGrid();
            Controls.Add(grid);
            Controls.Add(top);
            Controls.Add(bottom);
            grid.BringToFront();

            rules[0].Checked = true;
            foreach (var r in rules) r.CheckedChanged += (s, e) => { if (((RadioButton)s).Checked) ReapplyRule(); };
            btnA.Click += (s, e) => Browse(txtA, "Choose folder A");
            btnB.Click += (s, e) => Browse(txtB, "Choose folder B");
            btnScan.Click += async (s, e) => { if (cts != null) cts.Cancel(); else await ScanAsync(); };
            btnClean.Click += async (s, e) => { if (cts == null) await CleanAsync(); };
            btnProblems.Click += (s, e) => ShowProblems();
            timer.Tick += (s, e) => ShowProgress();
            FormClosing += (s, e) => { if (cts != null) { closing = true; cts.Cancel(); e.Cancel = true; } };
            btnProblems.Visible = false;
            if (args.Length > 0) txtA.Text = args[0];
            if (args.Length > 1) txtB.Text = args[1];
            lblStatus.Text = "Choose two folders, then scan. Nothing is removed until you click Clean up.";
            UpdateCleanButton();
        }

        int S(int px) { return (int)(px * scale); }

        void AddFolderRow(TableLayoutPanel t, int row, string label, TextBox box, Button browse)
        {
            box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            box.AllowDrop = true;
            box.DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            box.DragDrop += (s, e) => { var f = (string[])e.Data.GetData(DataFormats.FileDrop); if (Directory.Exists(f[0])) box.Text = f[0]; };
            t.Controls.Add(Lbl(label), 0, row);
            t.Controls.Add(box, 1, row);
            t.Controls.Add(browse, 2, row);
        }

        void Browse(TextBox box, string title)
        {
            string p = Native.PickFolder(Handle, title, box.Text);
            if (p != null) box.Text = p;
        }

        // ---- grid

        void SetupGrid()
        {
            grid.Dock = DockStyle.Fill;
            grid.VirtualMode = true;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.BackgroundColor = SystemColors.Window;
            grid.BorderStyle = BorderStyle.None;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.None;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.RowTemplate.Height = S(24);
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(grid, true, null);
            grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Remove", Width = S(62) });
            AddCol("Folder", 56, false); AddCol("Name", 230, false); AddCol("Location", 330, false);
            AddCol("Size", 80, true); AddCol("Created", 145, false); AddCol("Modified", 145, false);
            grid.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            grid.Columns[3].MinimumWidth = S(150);

            grid.CellValueNeeded += (s, e) => { if (e.RowIndex < rows.Count) e.Value = CellValue(rows[e.RowIndex], e.ColumnIndex); };
            grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < 0 || e.RowIndex >= rows.Count) return;
                var f = rows[e.RowIndex];
                e.CellStyle.BackColor = f.Group.Shade ? Color.FromArgb(240, 244, 249) : Color.White;
                e.CellStyle.ForeColor = f.Remove ? Color.FromArgb(176, 42, 42) : Color.FromArgb(24, 110, 60);
            };
            grid.CellContentClick += (s, e) => { if (e.ColumnIndex == 0 && e.RowIndex >= 0) Toggle(new[] { rows[e.RowIndex] }); };
            grid.CellContentDoubleClick += (s, e) => { if (e.ColumnIndex == 0 && e.RowIndex >= 0) Toggle(new[] { rows[e.RowIndex] }); };
            grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex > 0) Reveal(rows[e.RowIndex]); };
            grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.Space) { Toggle(Selected()); e.Handled = true; } };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Show in File Explorer", null, (s, e) => { foreach (var f in Selected().Take(1)) Reveal(f); });
            menu.Items.Add("Keep this one, remove its duplicates", null, (s, e) =>
            {
                if (cts != null) return;
                foreach (var f in Selected()) foreach (var o in f.Group.Files) o.Remove = o != f;
                Changed();
            });
            menu.Items.Add("Tick / untick selected (Space)", null, (s, e) => Toggle(Selected()));
            menu.Opening += (s, e) => { if (grid.SelectedRows.Count == 0) e.Cancel = true; };
            grid.ContextMenuStrip = menu;
            grid.CellMouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && !grid.Rows[e.RowIndex].Selected) { grid.ClearSelection(); grid.Rows[e.RowIndex].Selected = true; }
            };
        }

        void AddCol(string name, int width, bool right)
        {
            var c = new DataGridViewTextBoxColumn { HeaderText = name, Width = S(width), SortMode = DataGridViewColumnSortMode.NotSortable };
            if (right) c.DefaultCellStyle.Alignment = c.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
            grid.Columns.Add(c);
        }

        static object CellValue(Entry f, int col)
        {
            switch (col)
            {
                case 0: return f.Remove;
                case 1: return f.Side == 0 ? "A" : "B";
                case 2: return f.Path.Substring(f.Path.LastIndexOf('\\') + 1);
                case 3: return f.Path.Substring(0, f.Path.LastIndexOf('\\'));
                case 4: return Bytes(f.Size);
                case 5: return DateTime.FromFileTime(f.Created).ToString("g");
                default: return DateTime.FromFileTime(f.Modified).ToString("g");
            }
        }

        List<Entry> Selected() { return grid.SelectedRows.Cast<DataGridViewRow>().Where(r => r.Index < rows.Count).Select(r => rows[r.Index]).ToList(); }

        void Toggle(IList<Entry> files)
        {
            if (cts != null || files.Count == 0) return;
            bool v = !files[0].Remove;
            foreach (var f in files) f.Remove = v;
            Changed();
        }

        void Reveal(Entry f) { Process.Start("explorer.exe", "/select,\"" + f.Path + "\""); }

        void Changed() { grid.Invalidate(); UpdateCleanButton(); }

        void ReapplyRule()
        {
            if (result == null || cts != null) return;
            Scanner.ApplyRule(result, (KeepRule)Array.FindIndex(rules, r => r.Checked));
            Changed();
        }

        void Reload()
        {
            bool shade = false;
            rows = new List<Entry>();
            if (result != null) foreach (var g in result.Groups) { g.Shade = shade = !shade; rows.AddRange(g.Files); }
            grid.RowCount = 0;
            grid.RowCount = rows.Count;
            grid.ClearSelection();
            Changed();
        }

        void UpdateCleanButton()
        {
            var t = rows.Where(f => f.Remove).ToList();
            btnClean.Text = t.Count == 0 ? "Clean up" : string.Format("Clean up {0:N0} file{1} ({2})", t.Count, t.Count == 1 ? "" : "s", Bytes(t.Sum(f => f.Size)));
            btnClean.Enabled = t.Count > 0 && cts == null;
        }

        public static string Bytes(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < 4) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.0") + " " + u[i];
        }

        // ---- work

        void SetBusy(bool busy)
        {
            if (busy) { cts = new CancellationTokenSource(); progress = new Progress(); timer.Start(); }
            else { cts.Dispose(); cts = null; timer.Stop(); }
            btnScan.Text = busy ? "Cancel" : "Scan";
            btnScan.Enabled = true;
            foreach (Control c in new Control[] { txtA, txtB, btnA, btnB, chkWithin, chkEmpty, cmbMode, btnProblems }) c.Enabled = !busy;
            foreach (var r in rules) r.Enabled = !busy;
            bar.Visible = busy;
            UpdateCleanButton();
            if (!busy && closing) BeginInvoke((Action)Close);
        }

        void ShowProgress()
        {
            if (cts == null) return;
            if (cts.IsCancellationRequested) { lblStatus.Text = "Stopping…"; return; }
            var p = progress; long total = p.Total, done = Interlocked.Read(ref p.Done);
            if (total <= 0) { bar.Style = ProgressBarStyle.Marquee; lblStatus.Text = p.Stage + "… " + p.Files.ToString("N0") + " files"; return; }
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = (int)Math.Max(0, Math.Min(100, done * 100 / total));
            lblStatus.Text = p.Stage + "… " + (p.Files > 0 ? Bytes(done) + " of " + Bytes(total) : done.ToString("N0") + " of " + total.ToString("N0") + " files");
        }

        async Task ScanAsync()
        {
            string a, b;
            try
            {
                if (txtA.Text.Trim() == "" || txtB.Text.Trim() == "") throw new ArgumentException("Choose both folders first.");
                a = Scanner.Normalize(txtA.Text); b = Scanner.Normalize(txtB.Text);
                foreach (var d in new[] { a, b }) if (!Directory.Exists(d)) throw new ArgumentException("Folder not found:\n" + d);
                if (Scanner.Overlaps(a, b)) throw new ArgumentException("The two folders must be separate: one can't be the same as, or inside, the other.");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            result = null; problems = new List<string>(); btnProblems.Visible = false;
            Reload();
            SetBusy(true);
            string status;
            try
            {
                bool within = chkWithin.Checked; var p = progress; var ct = cts.Token;
                result = await Task.Run(() => Scanner.Scan(a, b, within, p, ct));
                problems = result.Problems;
                status = string.Format("{0:N0} files scanned in {1:0.0} s. {2}", result.FileCount, result.Elapsed.TotalSeconds,
                    result.Groups.Count == 0 ? "No duplicates found." : result.Groups.Count.ToString("N0") + (result.Groups.Count == 1 ? " set" : " sets") + " of duplicates.");
                if (result.CloudSkipped > 0) status += string.Format(" {0:N0} online-only files skipped.", result.CloudSkipped);
            }
            catch (Exception ex)
            {
                var agg = ex as AggregateException;
                if (agg != null) ex = agg.Flatten().InnerException;
                status = ex is OperationCanceledException ? "Scan cancelled." : "Scan failed: " + ex.Message;
            }
            SetBusy(false);
            ReapplyRule();
            Reload();
            lblStatus.Text = status;
            btnProblems.Visible = problems.Count > 0;
        }

        async Task CleanAsync()
        {
            var ticked = rows.Where(f => f.Remove).ToList();
            var mode = (CleanupMode)cmbMode.SelectedIndex;
            int allTicked = result.Groups.Count(g => g.Files.All(f => f.Remove));
            if (allTicked > 0)
            {
                MessageBox.Show(this, string.Format("{0:N0} set(s) have every copy ticked. Leave at least one copy unticked in each set.", allTicked), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (mode == CleanupMode.Recycle && ticked.Any(f => !Native.HasRecycleBin(f.Side == 0 ? result.RootA : result.RootB)))
            {
                MessageBox.Show(this, "Some ticked files are on a network or removable drive, which has no Recycle Bin. Choose \"Move to another folder\" or \"Delete permanently\" instead.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string dest = null;
            if (mode == CleanupMode.MoveToFolder)
            {
                dest = Native.PickFolder(Handle, "Choose where to move the duplicates", "");
                if (dest == null) return;
                if (Scanner.Overlaps(dest, result.RootA) || Scanner.Overlaps(dest, result.RootB))
                {
                    MessageBox.Show(this, "Choose a folder outside Folder A and Folder B.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            string what = mode == CleanupMode.Recycle ? "Move {0:N0} file(s) to the Recycle Bin?" : mode == CleanupMode.Permanent ? "Permanently delete {0:N0} file(s)? This can't be undone." : "Move {0:N0} file(s) to " + dest.Replace("{", "{{").Replace("}", "}}") + "?";
            string msg = string.Format(what, ticked.Count) + string.Format("\n\nFrom Folder A: {0:N0}\nFrom Folder B: {1:N0}\nTotal size: {2}",
                ticked.Count(f => f.Side == 0), ticked.Count(f => f.Side == 1), Bytes(ticked.Sum(f => f.Size)));
            if (MessageBox.Show(this, msg, "Clean up", MessageBoxButtons.OKCancel, mode == CleanupMode.Permanent ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

            SetBusy(true);
            string status;
            try
            {
                var tcs = new TaskCompletionSource<CleanupResult>();
                var scan = result; var p = progress; var ct = cts.Token; bool empty = chkEmpty.Checked; IntPtr owner = Handle;
                var th = new Thread(() => { try { tcs.SetResult(Cleaner.Run(scan, mode, dest, empty, owner, p, ct)); } catch (Exception ex) { tcs.SetException(ex); } });
                th.SetApartmentState(ApartmentState.STA);
                th.Start();
                var r = await tcs.Task;
                foreach (var g in result.Groups) g.Files.RemoveAll(r.Removed.Contains);
                result.Groups.RemoveAll(g => !Scanner.Qualifies(g.Files, result.WithinFolders));
                problems = r.Problems;
                status = string.Format("{0}{1:N0} files {2} ({3}).", r.Cancelled ? "Stopped early. " : "", r.Removed.Count,
                    mode == CleanupMode.Recycle ? "moved to the Recycle Bin" : mode == CleanupMode.Permanent ? "deleted" : "moved", Bytes(r.Bytes));
                if (problems.Count > 0) status += string.Format(" {0:N0} left in place.", problems.Count);
            }
            catch (Exception ex) { result = null; status = "Cleanup stopped: " + ex.Message + " Scan again to see what's left."; }
            SetBusy(false);
            Reload();
            lblStatus.Text = status;
            btnProblems.Visible = problems.Count > 0;
        }

        void ShowProblems()
        {
            using (var f = new Form { Text = "Skipped files", Font = Font, ClientSize = new Size(S(760), S(380)), StartPosition = FormStartPosition.CenterParent, ShowIcon = false, MinimizeBox = false })
            {
                f.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Text = string.Join("\r\n", problems), SelectionStart = 0 });
                f.ShowDialog(this);
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            ThreadPool.SetMinThreads(Math.Max(Environment.ProcessorCount, 32), 8);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
        }
    }
}
