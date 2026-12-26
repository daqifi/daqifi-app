using System.Runtime.InteropServices;

namespace Daqifi.Avalonia.Services;

/// <summary>
/// The notifications of macOS (<c>UNUserNotificationCenter</c>) through the Objective-C runtime. The app needs no
/// package for it, and the notification has the name and the icon of DAQiFi.
/// </summary>
/// <remarks>
/// The notification center belongs to an app bundle. In a process without one, <c>currentNotificationCenter</c>
/// throws an Objective-C exception, which ends the process. So nothing here calls it before
/// <see cref="IsAvailable"/> has looked at the bundle: a <c>dotnet run</c> has none.
/// </remarks>
internal static unsafe partial class MacNotifications
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";
    private const string Foundation = "/System/Library/Frameworks/Foundation.framework/Foundation";
    private const string UserNotifications = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";

    // UNAuthorizationOptionAlert.
    private const nint Alert = 1 << 2;

    private static readonly object Gate = new();
    private static readonly Lazy<bool> Available = new(IsInAppBundle);
    private static TaskCompletionSource<bool>? _asking;
    private static Block* _onAnswer;

    /// <summary>Whether this process is an app that can have notifications.</summary>
    public static bool IsAvailable => Available.Value;

    /// <summary>Asks the user, the first time. After that macOS answers at once with what the user said.</summary>
    public static Task<bool> AskAsync()
    {
        if (!IsAvailable) { return Task.FromResult(false); }

        lock (Gate)
        {
            // One question at a time. It can wait for the user for a long time.
            if (_asking is { Task.IsCompleted: false } asking) { return asking.Task; }
            _asking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_onAnswer is null) { _onAnswer = NewBlock(&OnAnswer); }
            InPool(() => SendAsk(Center(), Selector("requestAuthorizationWithOptions:completionHandler:"), Alert, (nint)_onAnswer));
            return _asking.Task;
        }
    }

    /// <summary>Shows a notification with no sound. macOS shows none when the user did not allow it.</summary>
    public static void Show(string name, string title, string text)
    {
        if (!IsAvailable) { return; }

        InPool(() =>
        {
            var content = Send(Send(Class("UNMutableNotificationContent"), Selector("alloc")), Selector("init"));
            Send(content, Selector("setTitle:"), Text(title));
            Send(content, Selector("setBody:"), Text(text));
            // No trigger: now.
            var request = Send(Class("UNNotificationRequest"), Selector("requestWithIdentifier:content:trigger:"), Text(name), content, 0);
            Send(content, Selector("release"));
            Send(Center(), Selector("addNotificationRequest:withCompletionHandler:"), request, 0);
        });
    }

    public static void Remove(string name)
    {
        if (!IsAvailable) { return; }

        InPool(() =>
        {
            var names = Send(Class("NSArray"), Selector("arrayWithObject:"), Text(name));
            Send(Center(), Selector("removePendingNotificationRequestsWithIdentifiers:"), names);
            Send(Center(), Selector("removeDeliveredNotificationsWithIdentifiers:"), names);
        });
    }

    private static bool IsInAppBundle()
    {
        if (!OperatingSystem.IsMacOS() || !NativeLibrary.TryLoad(Foundation, out _)) { return false; }

        var isBundle = false;
        InPool(() =>
        {
            var bundle = Send(Class("NSBundle"), Selector("mainBundle"));
            var path = Marshal.PtrToStringUTF8(Send(Send(bundle, Selector("bundlePath")), Selector("UTF8String")));
            isBundle = Send(bundle, Selector("bundleIdentifier")) != 0 && path?.EndsWith(".app", StringComparison.Ordinal) == true;
        });
        return isBundle && NativeLibrary.TryLoad(UserNotifications, out _);
    }

    [UnmanagedCallersOnly]
    private static void OnAnswer(nint block, byte isAllowed, nint error) => _asking?.TrySetResult(isAllowed != 0);

    /// <summary>
    /// An Objective-C block that keeps nothing, so macOS sees it as a global one: it makes no copy and never
    /// frees it. The layout is the public one of the compiler (Block-ABI-Apple).
    /// </summary>
    private static Block* NewBlock(delegate* unmanaged<nint, byte, nint, void> function)
    {
        const int isGlobal = 1 << 28;
        var descriptor = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));
        descriptor->Size = (nuint)sizeof(Block);
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        block->Class = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
        block->Flags = isGlobal;
        block->Function = function;
        block->Descriptor = descriptor;
        return block;
    }

    /// <summary>Frees what <paramref name="action"/> made. A thread of .NET has no pool of its own.</summary>
    private static void InPool(Action action)
    {
        var pool = PushPool();
        try
        {
            action();
        }
        finally
        {
            PopPool(pool);
        }
    }

    private static nint Center() => Send(Class("UNUserNotificationCenter"), Selector("currentNotificationCenter"));

    private static nint Text(string value) => SendText(Class("NSString"), Selector("stringWithUTF8String:"), value);

    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public nint Class;
        public int Flags;
        public int Reserved;
        public delegate* unmanaged<nint, byte, nint, void> Function;
        public BlockDescriptor* Descriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    [LibraryImport(ObjectiveC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);

    [LibraryImport(ObjectiveC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint PushPool();

    [LibraryImport(ObjectiveC, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void PopPool(nint pool);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint first);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint first, nint second);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint first, nint second, nint third);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial void SendAsk(nint target, nint selector, nint options, nint onAnswer);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendText(nint target, nint selector, string text);
}
