// il2native: System.Native's file system (SPEC section 10: every module gets the platform .NET's browser target gets,
// files over the host's file system). .NET's browser runtime runs System.Native's C over Emscripten's file system; here
// the host serves it through imports, with POSIX meaning. Paths go as UTF-16 (address, length in chars); a failure
// comes back as a negative PAL error code (Interop.Error), which becomes the last platform invoke error, as the
// library's generated marshalling would set it. Descriptors 0-2 are the console.
using System;
using System.Runtime.InteropServices;
using Il2Native.Runtime;
using Microsoft.Win32.SafeHandles;

internal static partial class Interop
{
    internal static unsafe partial class Sys
    {
        /// <summary>A host result: negative is a PAL error code, kept as the last error; -1 is returned for it.</summary>
        static int R(int r)
        {
            if (r >= 0) return r;
            Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform(-r));
            return -1;
        }

        static long R(long r)
        {
            if (r >= 0) return r;
            Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform((int)-r));
            return -1;
        }

        static int Fd(SafeHandle h) => (int)h.DangerousGetHandle();

        // ---------------- descriptors ----------------
        internal static partial SafeFileHandle Open(string filename, OpenFlags flags, int mode)
        {
            int fd;
            fixed (char* p = filename) fd = R(Platform.Fs.Open(p, filename.Length, (int)flags, mode));
            var h = new SafeFileHandle();
            Marshal.InitHandle(h, fd);
            return h;
        }

        internal static partial int Close(IntPtr fd) => (int)fd <= 2 ? 0 : R(Platform.Fs.Close((int)fd));

        internal static unsafe partial int Read(SafeHandle fd, byte* buffer, int count) => R(Platform.Fs.Read(Fd(fd), buffer, count));

        internal static unsafe partial int PRead(SafeHandle fd, byte* buffer, int bufferSize, long fileOffset) => R(Platform.Fs.PRead(Fd(fd), buffer, bufferSize, fileOffset));

        internal static unsafe partial int ReadFromNonblocking(SafeHandle fd, byte* buffer, int count) => R(Platform.Fs.Read(Fd(fd), buffer, count));

        internal static unsafe partial int Write(SafeHandle fd, byte* buffer, int bufferSize) => Write(fd.DangerousGetHandle(), buffer, bufferSize);

        /// <summary>Standard output and error go to the engine's log import (SPEC 10), as UTF-16; other descriptors are
        /// the host's files.</summary>
        internal static unsafe partial int Write(IntPtr fd, byte* buffer, int bufferSize)
        {
            if ((int)fd > 2) return R(Platform.Fs.Write((int)fd, buffer, bufferSize));
            if (bufferSize <= 0) return 0;
            char[] text = new char[bufferSize];
            int n = System.Text.Encoding.UTF8.GetChars(buffer, bufferSize, (char*)Rt.ArrayData(text), bufferSize);
            Platform.Write(Rt.ArrayData(text), n);
            return bufferSize;
        }

        internal static unsafe partial int WriteToNonblocking(SafeHandle fd, byte* buffer, int bufferSize) => Write(fd, buffer, bufferSize);

        internal static unsafe partial int PWrite(SafeHandle fd, byte* buffer, int bufferSize, long fileOffset) => R(Platform.Fs.PWrite(Fd(fd), buffer, bufferSize, fileOffset));

        // scatter and gather: the vectors in order, as readv/writev, stopping at a short transfer
        internal static unsafe partial long ReadV(SafeHandle fd, IOVector* vectors, int vectorCount) => Vectors(fd, vectors, vectorCount, -1, write: false);
        internal static unsafe partial long PReadV(SafeHandle fd, IOVector* vectors, int vectorCount, long fileOffset) => Vectors(fd, vectors, vectorCount, fileOffset, write: false);
        internal static unsafe partial long WriteV(SafeHandle fd, IOVector* vectors, int vectorCount) => Vectors(fd, vectors, vectorCount, -1, write: true);
        internal static unsafe partial long PWriteV(SafeHandle fd, IOVector* vectors, int vectorCount, long fileOffset) => Vectors(fd, vectors, vectorCount, fileOffset, write: true);

        static long Vectors(SafeHandle fd, IOVector* vectors, int count, long offset, bool write)
        {
            long total = 0;
            for (int i = 0; i < count; i++)
            {
                int len = (int)vectors[i].Count;
                int r = offset < 0
                    ? (write ? Platform.Fs.Write(Fd(fd), vectors[i].Base, len) : Platform.Fs.Read(Fd(fd), vectors[i].Base, len))
                    : (write ? Platform.Fs.PWrite(Fd(fd), vectors[i].Base, len, offset + total) : Platform.Fs.PRead(Fd(fd), vectors[i].Base, len, offset + total));
                if (r < 0) return total > 0 ? total : R(r);
                total += r;
                if (r < len) break;
            }
            return total;
        }

        internal static partial long LSeek(SafeFileHandle fd, long offset, SeekWhence whence) => R(Platform.Fs.LSeek(Fd(fd), offset, (int)whence));

        internal static partial int FTruncate(SafeFileHandle fd, long length) => R(Platform.Fs.FTruncate(Fd(fd), length));

        internal static partial int FSync(SafeFileHandle fd) => R(Platform.Fs.FSync(Fd(fd)));

        /// <summary>Emscripten's file system has no preallocation (posix_fallocate reports it unsupported).</summary>
        internal static partial int FAllocate(SafeFileHandle fd, long offset, long length) { Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform((int)Error.EOPNOTSUPP)); return -1; }

        internal static partial int PosixFAdvise(SafeFileHandle fd, long offset, long length, FileAdvice advice) => 0;

        internal static partial bool FileSystemSupportsLocking(SafeFileHandle fd, LockOperations lockOperation, bool accessWrite) => true;

        internal static partial class Fcntl
        {
            internal static partial int GetFD(SafeHandle fd) => 0;

            internal static partial int SetFD(SafeHandle fd, int flags) => 0;

            internal static partial int GetIsNonBlocking(SafeHandle fd, out bool isNonBlocking) { isNonBlocking = false; return 0; }
        }

        /// <summary>A copy of a whole file, by reading and writing (System.Native's fallback without copy_file_range).</summary>
        internal static partial int CopyFile(SafeFileHandle source, SafeFileHandle destination, long sourceLength)
        {
            byte[] buffer = new byte[64 * 1024];
            byte* b = (byte*)Rt.ArrayData(buffer);
            while (true)
            {
                int n = Platform.Fs.Read(Fd(source), b, buffer.Length);
                if (n < 0) return R(n);
                if (n == 0) return 0;
                for (int done = 0; done < n;)
                {
                    int w = Platform.Fs.Write(Fd(destination), b + done, n - done);
                    if (w < 0) return R(w);
                    done += w;
                }
            }
        }

        // ---------------- status ----------------
        internal static void FromStat(long* s, out FileStatus o)
        {
            o = default;
            o.Mode = (int)s[0];
            o.Size = s[1];
            o.Uid = (uint)s[2];
            o.Gid = (uint)s[3];
            o.ATime = s[4]; o.ATimeNsec = s[5];
            o.MTime = s[6]; o.MTimeNsec = s[7];
            o.CTime = s[8]; o.CTimeNsec = s[9];
            o.BirthTime = s[10]; o.BirthTimeNsec = s[11];
            o.Flags = s[10] != 0 || s[11] != 0 ? FileStatusFlags.HasBirthTime : FileStatusFlags.None;
            o.Dev = s[12]; o.RDev = s[13]; o.Ino = s[14];
            o.HardLinkCount = (int)s[15];
        }

        internal static partial int FStat(SafeHandle fd, out FileStatus output)
        {
            long* s = stackalloc long[16];
            int r = R(Platform.Fs.FStat(Fd(fd), s));
            FromStat(s, out output);
            return r;
        }

        static int StatCore(ReadOnlySpan<char> path, bool follow, out FileStatus output)
        {
            long* s = stackalloc long[16];
            int r;
            fixed (char* p = path) r = R(Platform.Fs.Stat(p, path.Length, follow ? 1 : 0, s));
            FromStat(s, out output);
            return r;
        }

        internal static partial int Stat(string path, out FileStatus output) => StatCore(path, true, out output);
        internal static partial int Stat(ReadOnlySpan<char> path, out FileStatus output) => StatCore(path, true, out output);
        internal static partial int LStat(string path, out FileStatus output) => StatCore(path, false, out output);
        internal static partial int LStat(ReadOnlySpan<char> path, out FileStatus output) => StatCore(path, false, out output);

        internal static partial int Access(string path, AccessMode mode) { fixed (char* p = path) return R(Platform.Fs.Access(p, path.Length, (int)mode)); }

        // ---------------- names ----------------
        internal static partial int Unlink(string pathname) { fixed (char* p = pathname) return R(Platform.Fs.Unlink(p, pathname.Length)); }

        internal static partial int MkDir(ReadOnlySpan<char> path, int mode) { fixed (char* p = path) return R(Platform.Fs.MkDir(p, path.Length, mode)); }

        internal static partial int RmDir(string path) { fixed (char* p = path) return R(Platform.Fs.RmDir(p, path.Length)); }

        internal static partial int Rename(ReadOnlySpan<char> oldPath, ReadOnlySpan<char> newPath)
        {
            fixed (char* a = oldPath) fixed (char* b = newPath) return R(Platform.Fs.Rename(a, oldPath.Length, b, newPath.Length));
        }

        internal static partial int Link(string source, string link)
        {
            fixed (char* a = source) fixed (char* b = link) return R(Platform.Fs.Link(a, source.Length, b, link.Length));
        }

        internal static partial int SymLink(string target, string linkPath)
        {
            fixed (char* a = target) fixed (char* b = linkPath) return R(Platform.Fs.SymLink(a, target.Length, b, linkPath.Length));
        }

        private static partial int ReadLink(ReadOnlySpan<char> path, ref byte buffer, int bufferSize)
        {
            fixed (char* p = path) fixed (byte* b = &buffer)
            {
                int n = R(Platform.Fs.ReadLink(p, path.Length, b, bufferSize));
                // (readlink fills at most the buffer: the caller grows it when the result fills it)
                return n < 0 ? n : Math.Min(n, bufferSize);
            }
        }

        internal static partial int ChMod(string path, int mode) { fixed (char* p = path) return R(Platform.Fs.ChMod(p, path.Length, mode)); }

        internal static partial int FChMod(SafeFileHandle fd, int mode) => R(Platform.Fs.FChMod(Fd(fd), mode));

        internal static unsafe partial int UTimensat(string path, TimeSpec* times) { fixed (char* p = path) return R(Platform.Fs.UTimens(p, path.Length, (long*)times)); }

        internal static unsafe partial int FUTimens(SafeHandle fd, TimeSpec* times) => R(Platform.Fs.FUTimens(Fd(fd), (long*)times));

        /// <summary>Emscripten's file system keeps no BSD flags: setting none succeeds, others are unsupported.</summary>
        internal static partial int LChflags(string path, uint flags) { if (flags == 0) return 0; Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform((int)Error.ENOTSUP)); return -1; }

        internal static partial int FChflags(SafeHandle fd, uint flags) { if (flags == 0) return 0; Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform((int)Error.ENOTSUP)); return -1; }

        // ---------------- directories ----------------
        /// <summary>An open directory: the host's handle, and the buffer its current entry's name is in (valid until
        /// the next ReadDir, as readdir's).</summary>
        sealed class Dir
        {
            public int Handle;
            public byte[] Name = new byte[1024];
        }
        static readonly System.Collections.Generic.Dictionary<nint, Dir> s_dirs = [];
        static nint s_nextDir = 1;

        internal static partial nint OpenDir(string path)
        {
            int h;
            fixed (char* p = path) h = R(Platform.Fs.OpenDir(p, path.Length));
            if (h < 0) return 0;
            lock (s_dirs)
            {
                nint id = s_nextDir++;
                s_dirs[id] = new Dir { Handle = h };
                return id;
            }
        }

        internal static unsafe partial int ReadDir(nint dir, DirectoryEntry* outputEntry)
        {
            Dir d;
            lock (s_dirs) d = s_dirs[dir];
            int type;
            int n = Platform.Fs.ReadDir(d.Handle, (byte*)Rt.ArrayData(d.Name), d.Name.Length, &type);
            if (n > d.Name.Length)
            {
                d.Name = new byte[n];
                n = Platform.Fs.ReadDir(d.Handle, (byte*)Rt.ArrayData(d.Name), d.Name.Length, &type);
            }
            if (n < 0) return R(n);
            // (0: the end, as readdir's -1 with no error)
            if (n == 0) return -1;
            outputEntry->Name = (byte*)Rt.ArrayData(d.Name);
            outputEntry->NameLength = n;
            outputEntry->InodeType = (NodeType)type;
            return 0;
        }

        internal static partial int CloseDir(nint dir)
        {
            Dir? d;
            lock (s_dirs) { s_dirs.Remove(dir, out d); }
            return d == null ? 0 : R(Platform.Fs.CloseDir(d.Handle));
        }

        // ---------------- the working directory ----------------
        private static unsafe partial byte* GetCwd(byte* buffer, int bufferLength)
        {
            int n = Platform.Fs.GetCwd(buffer, bufferLength);
            if (n < 0) { R(n); return null; }
            if (n >= bufferLength) { Marshal.SetLastPInvokeError(Il2Native.Runtime.Natives.Errno.PalToPlatform((int)Error.ERANGE)); return null; }
            buffer[n] = 0;
            return buffer;
        }

        internal static partial int ChDir(string path) { fixed (char* p = path) return R(Platform.Fs.ChDir(p, path.Length)); }
    }
}
