// il2native: the WASM platform layer (Platform.cs): files over the host's file system, with POSIX meaning (System.Native's file system, Interop.Files.cs, is over these).
using System;

namespace Il2Native.Runtime
{
    public static unsafe partial class Platform
    {
        /// <summary>The host's file system: paths as UTF-16 (address, length in chars); a failure is a negative PAL error code (Interop.Error).</summary>
        public static unsafe class Fs
        {
            [Import("il2native", "fs_open")] public static extern int Open(char* path, int len, int flags, int mode);
            [Import("il2native", "fs_close")] public static extern int Close(int fd);
            [Import("il2native", "fs_read")] public static extern int Read(int fd, byte* buffer, int count);
            [Import("il2native", "fs_pread")] public static extern int PRead(int fd, byte* buffer, int count, long offset);
            [Import("il2native", "fs_write")] public static extern int Write(int fd, byte* buffer, int count);
            [Import("il2native", "fs_pwrite")] public static extern int PWrite(int fd, byte* buffer, int count, long offset);
            [Import("il2native", "fs_lseek")] public static extern long LSeek(int fd, long offset, int whence);
            /// <summary>Into out: 16 longs (mode, size, uid, gid, atime s/ns, mtime s/ns, ctime s/ns, birth s/ns, dev, rdev, ino, nlink).</summary>
            [Import("il2native", "fs_fstat")] public static extern int FStat(int fd, long* stat);
            [Import("il2native", "fs_stat")] public static extern int Stat(char* path, int len, int follow, long* stat);
            [Import("il2native", "fs_ftruncate")] public static extern int FTruncate(int fd, long length);
            [Import("il2native", "fs_fsync")] public static extern int FSync(int fd);
            [Import("il2native", "fs_access")] public static extern int Access(char* path, int len, int mode);
            [Import("il2native", "fs_unlink")] public static extern int Unlink(char* path, int len);
            [Import("il2native", "fs_mkdir")] public static extern int MkDir(char* path, int len, int mode);
            [Import("il2native", "fs_rmdir")] public static extern int RmDir(char* path, int len);
            [Import("il2native", "fs_rename")] public static extern int Rename(char* from, int fromLen, char* to, int toLen);
            [Import("il2native", "fs_link")] public static extern int Link(char* from, int fromLen, char* to, int toLen);
            [Import("il2native", "fs_symlink")] public static extern int SymLink(char* target, int targetLen, char* link, int linkLen);
            /// <summary>The link's target as UTF-8 into the buffer: its length in bytes (all of it, even past the buffer).</summary>
            [Import("il2native", "fs_readlink")] public static extern int ReadLink(char* path, int len, byte* buffer, int size);
            [Import("il2native", "fs_opendir")] public static extern int OpenDir(char* path, int len);
            /// <summary>The next entry's name as UTF-8 into the buffer: its length (0 at the end), the node type into *type.</summary>
            [Import("il2native", "fs_readdir")] public static extern int ReadDir(int dir, byte* name, int size, int* type);
            [Import("il2native", "fs_closedir")] public static extern int CloseDir(int dir);
            /// <summary>The working directory as UTF-8 into the buffer: its length in bytes.</summary>
            [Import("il2native", "fs_getcwd")] public static extern int GetCwd(byte* buffer, int size);
            [Import("il2native", "fs_chdir")] public static extern int ChDir(char* path, int len);
            [Import("il2native", "fs_chmod")] public static extern int ChMod(char* path, int len, int mode);
            [Import("il2native", "fs_fchmod")] public static extern int FChMod(int fd, int mode);
            /// <summary>Access and modification times (seconds and nanoseconds each; null: now).</summary>
            [Import("il2native", "fs_utimens")] public static extern int UTimens(char* path, int len, long* times);
            [Import("il2native", "fs_futimens")] public static extern int FUTimens(int fd, long* times);
        }
    }
}
