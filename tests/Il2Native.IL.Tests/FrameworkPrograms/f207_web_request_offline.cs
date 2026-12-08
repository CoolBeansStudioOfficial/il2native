// System.Net.Requests (the library's Unix build: browser builds of it are PlatformNotSupported): WebRequest, HttpWebRequest, WebHeaderCollection, WebClient and
// ServicePointManager in what they do with no network.
#pragma warning disable SYSLIB0014
using System;
using System.Net;
using System.Net.Cache;

static class Program
{
    static void Main()
    {
        var req = (HttpWebRequest)WebRequest.Create("http://example.test:8080/a?b=1");
        req.Method = "POST";
        req.ContentType = "text/plain";
        req.UserAgent = "probe";
        req.Headers["X-One"] = "1";
        req.Headers.Add("X-Two", "2");
        req.Timeout = 1234;
        req.KeepAlive = false;
        Console.WriteLine(req.RequestUri + " " + req.Method + " " + req.ContentType + " " + req.UserAgent + " " + req.Timeout + " " + req.KeepAlive + " " + req.Host);
        Console.WriteLine(string.Join(",", req.Headers.AllKeys) + " " + req.Headers["x-one"]);
        try { req.Headers["Content-Length"] = "5"; } catch (ArgumentException e) { Console.WriteLine("restricted " + e.GetType().Name); }
        try { WebRequest.Create("nope://x/"); } catch (NotSupportedException) { Console.WriteLine("scheme"); }
        Console.WriteLine(WebRequest.Create("file:///tmp/x").GetType().Name + " " + WebRequest.Create("ftp://example.test/f").GetType().Name);
        Console.WriteLine(WebRequest.CreateHttp("https://example.test/").GetType().Name);

        var headers = new WebHeaderCollection { { HttpRequestHeader.Accept, "a/b" }, { "X-Z", "z" } };
        Console.WriteLine(headers.Count + " " + headers[HttpRequestHeader.Accept] + " " + headers.ToString().Replace("\r\n", "|"));

        var first = ServicePointManager.FindServicePoint(new Uri("http://example.test:8080/a"));
        var again = ServicePointManager.FindServicePoint(new Uri("http://example.test:8080/b"));
        Console.WriteLine(ReferenceEquals(first, again) + " " + first.Address + " " + first.ConnectionName + " " + (first.ConnectionLimit == ServicePointManager.DefaultConnectionLimit));
        try { first.ConnectionLimit = 0; } catch (ArgumentOutOfRangeException) { Console.WriteLine("limit"); }
        var policy = new HttpRequestCachePolicy(HttpRequestCacheLevel.NoCacheNoStore);
        Console.WriteLine(policy.Level);
        var client = new WebClient { BaseAddress = "http://example.test/base/" };
        Console.WriteLine(client.BaseAddress);
    }
}
