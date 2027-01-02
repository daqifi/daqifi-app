using System.Net; using System.Net.Sockets; using System.Text;
// A proxy that wants the Windows sign-in. What does HttpClient answer it?
var l = new TcpListener(IPAddress.Loopback, 18080); l.Start();
_ = Task.Run(async () => { while (true) { var c = await l.AcceptTcpClientAsync(); _ = Serve(c); } });
async Task Serve(TcpClient c)
{
    try {
        var s = c.GetStream(); var buf = new byte[65536];
        while (true)
        {
            var text = ""; while (!text.Contains("\r\n\r\n")) { var n = await s.ReadAsync(buf); if (n == 0) return; text += Encoding.Latin1.GetString(buf, 0, n); }
            var auth = text.Split("\r\n").FirstOrDefault(x => x.StartsWith("Proxy-Authorization"));
            Console.WriteLine("   proxy got: " + text.Split("\r\n")[0] + " | " + (auth is null ? "no sign-in" : auth[..Math.Min(40, auth.Length)]));
            await s.WriteAsync(Encoding.Latin1.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: " + args[0] + "\r\nContent-Length: 0\r\nProxy-Connection: keep-alive\r\n\r\n"));
        }
    } catch (Exception e) { Console.WriteLine("   proxy: " + e.Message); }
}
foreach (var with in new[] { false, true })
{
    Console.WriteLine($"{args[0]}, default credentials: {with}; proxy class {HttpClient.DefaultProxy.GetType().Name}, goes to {HttpClient.DefaultProxy.GetProxy(new Uri("https://api.github.com/"))}");
    if (with) HttpClient.DefaultProxy.Credentials = CredentialCache.DefaultCredentials;
    using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    try { Console.WriteLine("   " + (await h.GetAsync("https://api.github.com/")).StatusCode); } catch (Exception e) { Console.WriteLine("   client: " + e.Message + " / " + e.InnerException?.Message); }
}
