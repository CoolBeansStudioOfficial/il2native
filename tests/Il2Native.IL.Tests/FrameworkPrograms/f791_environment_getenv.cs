// Environment.GetEnvironmentVariable reads one variable through getenv (Interop.Sys.GetEnv over the host's block) until
// a variable is set, as upstream's Unix code does; the whole block is parsed into a dictionary only by
// GetEnvironmentVariables and SetEnvironmentVariable. The two must agree: every variable read before the block is
// parsed has the value the parsed block gives it; a name ends at its first zero char; an unknown name is null.
using System;
using System.Collections;

static class Program
{
    static readonly string[] s_names = ["PATH", "Path", "HOME", "USERPROFILE", "TEMP", "TMP", "OS", "SystemRoot", "USER",
        "SHELL", "PWD", "LANG", "DOTNET_GCHeapHardLimit", "IL2NATIVE_FRAMEWORK", "IL2NATIVE_SHARD", "CI", "GITHUB_ACTIONS"];

    static void Main()
    {
        Console.WriteLine(Environment.GetEnvironmentVariable("IL2NATIVE_F224_NO_SUCH_VARIABLE") ?? "(null)");
        var before = new string?[s_names.Length];
        int truncated = 0;
        for (int i = 0; i < s_names.Length; i++)
        {
            before[i] = Environment.GetEnvironmentVariable(s_names[i]);
            if (Environment.GetEnvironmentVariable(s_names[i] + "\0tail") != before[i]) truncated++;
        }
        Console.WriteLine("a name ends at its first zero char: " + (truncated == 0));
        try { Environment.GetEnvironmentVariable(null!); }
        catch (ArgumentNullException e) { Console.WriteLine(e.GetType().Name + " " + e.ParamName); }

        IDictionary all = Environment.GetEnvironmentVariables();
        int differ = 0;
        for (int i = 0; i < s_names.Length; i++)
            if (all.Contains(s_names[i]) && (string?)all[s_names[i]] != before[i]) differ++;
        Console.WriteLine("read one by one, the same as the parsed block: " + (differ == 0));

        Environment.SetEnvironmentVariable("IL2NATIVE_F224_SET", "value é中\U0001F600");
        Console.WriteLine(Environment.GetEnvironmentVariable("IL2NATIVE_F224_SET") == "value é中\U0001F600");
        Environment.SetEnvironmentVariable("IL2NATIVE_F224_SET", null);
        Console.WriteLine(Environment.GetEnvironmentVariable("IL2NATIVE_F224_SET") ?? "(null)");
    }
}
