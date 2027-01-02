using System.Net; using System.Net.Security; using System.Net.Sockets; using System.Reflection; using System.Runtime.Loader; using System.Text;
// A proxy that checks the Windows sign-in for real, and then lets the client through.
var l = new TcpListener(IPAddress.Loopback, 18080); l.Start();
_ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Serve(c); } });
async Task Serve(TcpClient c)
{
    try {
        var s = c.GetStream(); var buf = new byte[65536]; NegotiateAuthentication? a = null;
        while (true)
        {
            var text = ""; while (!text.Contains("\r\n\r\n")) { var n = await s.ReadAsync(buf); if (n == 0) return; text += Encoding.Latin1.GetString(buf, 0, n); }
            var line = text.Split("\r\n")[0]; var auth = text.Split("\r\n").FirstOrDefault(x => x.StartsWith("Proxy-Authorization: "))?.Split(' ');
            string answer = args[1];
            if (auth is not null)
            {
                a ??= new NegotiateAuthentication(new NegotiateAuthenticationServerOptions { Package = args[1] });
                var blob = a.GetOutgoingBlob(Convert.FromBase64String(auth[2]), out var status);
                if (status == NegotiateAuthenticationStatusCode.Completed)
                {
                    Console.WriteLine($"   proxy lets in: {line}, {a.Package}, a user: {a.RemoteIdentity.IsAuthenticated}");
                    var host = line.Split(' ')[1].Split(':'); using var t = new TcpClient(); await t.ConnectAsync(host[0], int.Parse(host[1]));
                    await s.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray()); await Task.WhenAny(s.CopyToAsync(t.GetStream()), t.GetStream().CopyToAsync(s)); return;
                }
                Console.WriteLine($"   proxy: {status}"); if (blob is not null) answer += " " + Convert.ToBase64String(blob);
            }
            else Console.WriteLine("   proxy asks: " + line);
            await s.WriteAsync(Encoding.Latin1.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: " + answer + "\r\nContent-Length: 0\r\nProxy-Connection: keep-alive\r\n\r\n"));
        }
    } catch (Exception e) { Console.WriteLine("   proxy: " + e.Message); }
}
var dir = args[0]; AssemblyLoadContext.Default.Resolving += (c, n) => File.Exists(Path.Combine(dir, n.Name + ".dll")) ? c.LoadFromAssemblyPath(Path.Combine(dir, n.Name + ".dll")) : null;
var all = (BindingFlags)60; var app = AssemblyLoadContext.Default.LoadFromAssemblyPath(Directory.GetFiles(dir, "*.dll").First(f => Path.GetFileName(f) is "DAQiFi.dll" or "Daqifi.Avalonia.Desktop.dll"));
foreach (var with in new[] { false, true })
{
    Console.WriteLine($"{args[1]}, with the change: {with}");
    if (with) app.GetType("Daqifi.Avalonia.Program")!.GetMethod("AnswerTheProxyOfWindows", all)!.Invoke(null, null);
    try
    {
        dynamic d = Activator.CreateInstance(app.GetType("Daqifi.Avalonia.UpdateDownloader")!, true)!;
        var m = d.GetType().GetMethod("DownloadString"); var t = (Task<string>)m.Invoke(d, new object?[] { "https://api.github.com/repos/daqifi/daqifi-app/releases/latest", new Dictionary<string, string> { ["User-Agent"] = "test" }, 1.0 });
        Console.WriteLine("   the app's downloader got " + (await t).Length + " characters");
    }
    catch (Exception e) { Console.WriteLine("   the app's downloader: " + e.Message); }
}
