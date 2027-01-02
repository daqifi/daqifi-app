// Only for the scratch check: causes errors in the Android app.
using Android.App;
using Android.Content;
using Daqifi.Desktop.Common.Loggers;
namespace Daqifi.Avalonia.Android;
[BroadcastReceiver(Name = "com.daqifi.zz.Errors", Exported = true)]
public class ZzErrors : BroadcastReceiver
{
    private static string Flag(Context c) => System.IO.Path.Combine(c.FilesDir!.AbsolutePath, "zz-crash-at-start");
    public static void AtStart(Context c)
    {
        if (!System.IO.File.Exists(Flag(c))) return;
        System.IO.File.Delete(Flag(c)); throw new InvalidOperationException("TEST crash at the start");
    }
    public override void OnReceive(Context? context, Intent? intent)
    {
        switch (intent?.GetStringExtra("mode"))
        {
            case "handled":
                try { throw new InvalidOperationException("TEST handled"); }
                catch (Exception ex) { AppLogger.Instance.Error(ex, "TEST message of a handled error"); }
                break;
            case "ui": global::Avalonia.Threading.Dispatcher.UIThread.Post(() => throw new InvalidOperationException("TEST unhandled on the UI thread")); break;
            case "thread": new Thread(() => throw new InvalidOperationException("TEST unhandled on a thread")).Start(); break;
            case "flag": System.IO.File.WriteAllText(Flag(context!), "x"); break;
        }
    }
}
