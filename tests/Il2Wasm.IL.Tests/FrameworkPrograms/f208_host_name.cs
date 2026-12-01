// IPGlobalProperties reads the host's name (the library's Linux build over the host's name import); an SmtpClient built with no host reads it too, and has no ServicePoint.
#pragma warning disable SYSLIB0014
using System;
using System.Net.Mail;
using System.Net.NetworkInformation;

static class Program
{
    static void Main()
    {
        var p = IPGlobalProperties.GetIPGlobalProperties();
        Console.WriteLine(p.HostName.Length > 0);
        try { _ = new SmtpClient().ServicePoint; Console.WriteLine("no throw"); }
        catch (InvalidOperationException) { Console.WriteLine("no host"); }
        catch (Exception e) { Console.WriteLine(e); }
        Console.WriteLine(new SmtpClient("smtp.example.test", 2525).ServicePoint.Address.Authority);
    }
}
