// IdnMapping on a host with no ICU (SmtpClient's constructor maps the host name to ASCII with it).
using System;
using System.Globalization;

static class Program
{
    static void Main()
    {
        var m = new IdnMapping();
        foreach (var s in new[] { "example.test", "EXAMPLE", "bücher.example", "a.b.c" })
        {
            try { Console.WriteLine(m.GetAscii(s) + " " + m.GetUnicode(m.GetAscii(s))); }
            catch (Exception e) { Console.WriteLine(e.GetType().Name); }
        }
        Console.WriteLine(new IdnMapping { AllowUnassigned = true, UseStd3AsciiRules = true }.GetAscii("host-1"));
    }
}
