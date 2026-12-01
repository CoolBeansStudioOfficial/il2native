using System;
using System.IO;
using System.IO.IsolatedStorage;

public static class P
{
    public static int Main()
    {
        try
        {
            using var store = IsolatedStorageFile.GetUserStoreForApplication();
            store.CreateDirectory("dir");
            using (var w = new StreamWriter(new IsolatedStorageFileStream("dir/a.txt", FileMode.Create, store))) w.Write("hello");
            using (var r = new StreamReader(new IsolatedStorageFileStream("dir/a.txt", FileMode.Open, store))) Console.WriteLine(r.ReadToEnd());
            Console.WriteLine(string.Join(",", store.GetFileNames("dir/*")) + " " + store.DirectoryExists("dir"));
        }
        catch (Exception e) { Console.WriteLine(e); }
        return 0;
    }
}
