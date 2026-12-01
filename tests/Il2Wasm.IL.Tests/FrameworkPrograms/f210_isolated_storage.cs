// System.IO.IsolatedStorage (the library's Unix build; the browser build is PlatformNotSupported): an application's store holds directories and files, and is removed after.
using System;
using System.IO;
using System.IO.IsolatedStorage;
using System.Linq;

static class Program
{
    static void Main()
    {
        using var store = IsolatedStorageFile.GetUserStoreForApplication();
        store.Remove();
        using var fresh = IsolatedStorageFile.GetUserStoreForApplication();
        fresh.CreateDirectory("dir/sub");
        using (var w = new StreamWriter(new IsolatedStorageFileStream("dir/a.txt", FileMode.Create, fresh))) w.Write("hello");
        using (var w = new StreamWriter(fresh.OpenFile("dir/sub/b.txt", FileMode.Create))) w.Write("world!");
        using (var r = new StreamReader(fresh.OpenFile("dir/a.txt", FileMode.Open))) Console.WriteLine(r.ReadToEnd());
        Console.WriteLine(string.Join(",", fresh.GetFileNames("dir/*").OrderBy(x => x)) + " " + string.Join(",", fresh.GetDirectoryNames("dir/*").OrderBy(x => x)));
        Console.WriteLine(fresh.FileExists("dir/a.txt") + " " + fresh.FileExists("dir/none.txt") + " " + fresh.DirectoryExists("dir/sub") + " " + fresh.DirectoryExists("nope"));
        Console.WriteLine(fresh.GetCreationTime("dir/a.txt") <= DateTimeOffset.Now.AddMinutes(1));
        fresh.CopyFile("dir/a.txt", "dir/c.txt");
        fresh.MoveFile("dir/c.txt", "dir/sub/d.txt");
        Console.WriteLine(string.Join(",", fresh.GetFileNames("dir/sub/*").OrderBy(x => x)));
        fresh.DeleteFile("dir/sub/d.txt");
        Console.WriteLine(fresh.GetFileNames("dir/sub/*").Length);
        try { fresh.CreateDirectory("../out"); } catch (ArgumentException) { Console.WriteLine("escape"); }
        Console.WriteLine(fresh.Quota > 0 || fresh.Quota == 0);
        fresh.Remove();
        using var after = IsolatedStorageFile.GetUserStoreForApplication();
        Console.WriteLine(after.DirectoryExists("dir"));
        after.Remove();
    }
}
