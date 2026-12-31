using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

namespace CanopyTests;

/// <summary>Canopy as WebAssembly, on the graphics card of a browser.</summary>
public class BrowserTests
{
    /// <summary>The random programs: the seed, and whether it is one without trees.</summary>
    static readonly (int Seed, bool Flat)[] Programs = [(7001, true), (7002, true), (7003, true), (7004, true), (7005, false), (7006, false)];

    /// <summary>The examples and random programs give scalar's bytes in a browser too. Canopy.Browser says what it compares.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public async Task A_browser_gives_the_same_bytes_as_scalar()
    {
        var edge = Edge();
        var app = Publish();
        var images = Programs.ToDictionary(p => $"seed={p.Seed}&flat={p.Flat}", p => RandomPrograms.Image(p.Seed, p.Flat));
        var expected = Expected(images);

        using var server = new HttpListener();
        var port = FreePort();
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var profile = Path.Combine(AppContext.BaseDirectory, $"edge-{Guid.NewGuid():N}");
        var start = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var argument in (string[])["--headless=new", "--enable-unsafe-webgpu", "--disable-gpu-sandbox", "--ignore-gpu-blocklist", "--no-first-run", "--disable-extensions", $"--user-data-dir={profile}", $"http://localhost:{port}/"])
            start.ArgumentList.Add(argument);
        var said = new List<string>();
        using var browser = Process.Start(start)!;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            while (!said.Contains("end"))
            {
                HttpListenerContext asked;
                try
                {
                    asked = await server.GetContextAsync().WaitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail($"The browser did not finish. It said:\n{string.Join('\n', said)}");
                    return;
                }

                await Answer(asked, app, images, expected, said);
            }
        }
        finally
        {
            // Only the browser that was started here.
            browser.Kill(entireProcessTree: true);
            browser.WaitForExit();
            try
            {
                Directory.Delete(profile, recursive: true);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
            {
                // Something of the browser still holds a file. It is in the folder of the built tests.
            }
        }

        var log = string.Join('\n', said);
        Assert.False(log.Contains("FAIL", StringComparison.Ordinal), log);
        var summary = Assert.Single(said, line => line.StartsWith("compared ", StringComparison.Ordinal));
        Assert.DoesNotContain("cards 0", summary);
    }

    static async Task Answer(HttpListenerContext asked, string app, Dictionary<string, byte[]> images, byte[] expected, List<string> said)
    {
        var (request, response) = (asked.Request, asked.Response);
        var path = request.Url!.AbsolutePath.TrimStart('/');
        byte[] content = [];
        if (request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(request.InputStream);
            said.Add(await reader.ReadToEndAsync());
        }
        else if (path == "programs") content = System.Text.Encoding.UTF8.GetBytes(string.Join('\n', images.Keys));
        else if (path == "program") content = images[request.Url.Query.TrimStart('?')];
        else if (path == "expected") content = expected;
        else
        {
            var file = Path.Combine(app, path == "" ? "index.html" : path);
            if (File.Exists(file))
            {
                content = await File.ReadAllBytesAsync(file);
                response.ContentType = Path.GetExtension(file) switch { ".html" => "text/html", ".js" or ".mjs" => "text/javascript", ".wasm" => "application/wasm", ".json" => "application/json", _ => "application/octet-stream" };
            }
            else response.StatusCode = 404;
        }

        response.ContentLength64 = content.Length;
        await response.OutputStream.WriteAsync(content);
        response.Close();
    }

    /// <summary>What scalar gives on .NET for every case, a line each.</summary>
    static byte[] Expected(Dictionary<string, byte[]> images)
    {
        var lines = new System.Text.StringBuilder();
        foreach (var (name, pipeline, input) in Cases.All(images.Select(i => (i.Key, Assembly.Load(i.Value)))))
        {
            var result = pipeline.GetMethod("Run")!.Invoke(null, [input(), Canopy.Device.Scalar, null])!;
            Assert.Equal(Canopy.RunStatus.Done, result.GetType().GetProperty("Status")!.GetValue(result));
            lines.Append(name).Append('\t').Append(Cases.Written(result)).Append('\n');
        }

        return System.Text.Encoding.UTF8.GetBytes(lines.ToString());
    }

    /// <summary>Publishes Canopy.Browser beside the built tests, and says where its pages are.</summary>
    static string Publish()
    {
        var project = typeof(BrowserTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "Browser").Value!;
        var folder = Path.Combine(AppContext.BaseDirectory, "browser");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in (string[])["publish", project, "-c", "Release", "-o", folder, "--nologo", "-v", "q", "-nodeReuse:false"]) start.ArgumentList.Add(argument);
        using var build = Process.Start(start)!;
        var output = build.StandardOutput.ReadToEnd();
        build.WaitForExit();
        Assert.True(build.ExitCode == 0, $"Canopy.Browser could not be published, which needs the runtime for browser-wasm.\n{output}");
        return Path.Combine(folder, "wwwroot");
    }

    /// <summary>A browser is expected on every machine that tests. Without one the test fails.</summary>
    static string Edge()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var core = Path.Combine(programs, "Microsoft", "EdgeCore");
        var found = ((string[])
        [
            Path.Combine(programs, "Microsoft", "Edge", "Application", "msedge.exe"),
            .. Directory.Exists(core) ? Directory.GetDirectories(core).OrderDescending().Select(d => Path.Combine(d, "msedge.exe")) : [],
        ]).FirstOrDefault(File.Exists);
        return found ?? throw new FileNotFoundException("Microsoft Edge is expected and missing.");
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
