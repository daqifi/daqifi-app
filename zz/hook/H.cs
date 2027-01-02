using System.Reflection;
// A startup hook that causes an error in the running, published app. ERR_MODE says which one.
internal class StartupHook
{
    public static void Initialize()
    {
        var mode = Environment.GetEnvironmentVariable("ERR_MODE"); if (string.IsNullOrEmpty(mode)) return;
        if (mode == "main") throw new InvalidOperationException("TEST before Main");
        var wait = int.Parse(Environment.GetEnvironmentVariable("ERR_WAIT") ?? "9000");
        new Thread(() =>
        {
            Thread.Sleep(wait);
            Assembly A(string n) => AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == n);
            switch (mode)
            {
                case "handled":
                    var t = A("Daqifi.Avalonia").GetType("Daqifi.Desktop.Common.Loggers.AppLogger")!;
                    try { throw new InvalidOperationException("TEST handled"); }
                    catch (Exception ex) { t.GetMethod("Error", [typeof(Exception), typeof(string)])!.Invoke(t.GetProperty("Instance")!.GetValue(null), [ex, "TEST message of a handled error"]); }
                    break;
                case "thread": throw new InvalidOperationException("TEST unhandled on a thread");
                case "ui":
                    var d = A("Avalonia.Base").GetType("Avalonia.Threading.Dispatcher")!; var ui = d.GetProperty("UIThread")!.GetValue(null);
                    var post = d.GetMethods().First(m => m.Name == "Post" && m.GetParameters()[0].ParameterType == typeof(Action));
                    var p = post.GetParameters(); var args = new object?[p.Length]; args[0] = (Action)(() => throw new InvalidOperationException("TEST unhandled on the UI thread"));
                    for (var i = 1; i < p.Length; i++) args[i] = p[i].DefaultValue is DBNull or null ? Activator.CreateInstance(p[i].ParameterType) : p[i].DefaultValue;
                    post.Invoke(ui, args); break;
                case "task":
                    Fault(); for (var i = 0; i < 5; i++) { Thread.Sleep(300); GC.Collect(); GC.WaitForPendingFinalizers(); } break;
                case "failfast": Environment.FailFast("TEST fail fast"); break;
            }
        }) { IsBackground = true }.Start();
    }
    static void Fault() => _ = Task.Run(() => throw new InvalidOperationException("TEST unobserved task"));
}
