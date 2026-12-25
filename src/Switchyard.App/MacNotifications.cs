using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Switchyard.Core;

namespace Switchyard.App;

/// <summary>
/// The notification centre of macOS, called through the Objective-C runtime. Unlike a script it shows the app's own name and
/// icon, and tells about clicks. It only works for an app bundle: without one, macOS ends the process.
/// </summary>
static class MacNotifications
{
    const string ObjC = "/usr/lib/libobjc.dylib";
    [DllImport(ObjC)] static extern nint objc_getClass(string name);
    [DllImport(ObjC)] static extern nint sel_registerName(string name);
    [DllImport(ObjC)] static extern nint objc_allocateClassPair(nint parent, string name, nint extra);
    [DllImport(ObjC)] static extern void objc_registerClassPair(nint type);
    [DllImport(ObjC)] static extern byte class_addMethod(nint type, nint selector, nint body, string signature);
    [DllImport(ObjC)] static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)] static extern void objc_autoreleasePoolPop(nint pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector, nint a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector, nint a, nint b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector, nint a, nint b, nint c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint target, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    static nint Call(nint target, string method) => Send(target, sel_registerName(method));
    static nint Text(string text) => Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), text);
    static string? Text(nint text) => text == 0 ? null : Marshal.PtrToStringUTF8(Call(text, "UTF8String"));

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Presented(nint self, nint selector, nint center, nint notification, nint done);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Answered(nint self, nint selector, nint center, nint response, nint done);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Allowed(nint block, byte granted, nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Added(nint block, nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Done(nint block);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void DoneWith(nint block, nint options);

    const int ListAndBanner = 8 | 16, Alerts = 4;
    static readonly ConcurrentDictionary<string, Action> Clicks = [];
    static readonly ConcurrentQueue<Action> Waiting = [];

    // Native code keeps pointers to these, so they must never be collected.
    static readonly Presented OnPresented = (_, _, _, _, done) => Marshal.GetDelegateForFunctionPointer<DoneWith>(InvokeOf(done))(done, ListAndBanner);
    static readonly Answered OnAnswered = (_, _, _, response, done) =>
    {
        try
        {
            var id = Text(Call(Call(Call(response, "notification"), "request"), "identifier"));
            if (id is not null && Clicks.TryRemove(id, out var clicked)) clicked();
        }
        catch (Exception e) { Log.Write("A click on a notification failed", e); } // It must not reach native code.
        Marshal.GetDelegateForFunctionPointer<Done>(InvokeOf(done))(done);
    };
    static readonly Allowed OnAllowed = (_, granted, error) => { Refused(error); if (Waiting.TryDequeue(out var show) && granted != 0) show(); };
    static readonly Added OnAdded = (_, error) => Refused(error);
    static void Refused(nint error) { if (error != 0) Log.Write($"macOS refused a notification: {Text(Call(error, "localizedDescription"))}"); }

    static readonly Lazy<nint> Center = new(Open);
    static nint _allowed, _added;

    public static bool Available { get; } = OperatingSystem.IsMacOS() && HasBundle();

    static bool HasBundle()
    {
        var pool = objc_autoreleasePoolPush();
        try { return Call(Call(objc_getClass("NSBundle"), "mainBundle"), "bundleIdentifier") != 0; }
        finally { objc_autoreleasePoolPop(pool); }
    }

    /// <summary>The first time, macOS asks the user. A later one with the same id takes the place of the earlier.</summary>
    public static void Show(string id, string title, string text, Action clicked, int options = Alerts)
    {
        var center = Center.Value;
        Clicks[id] = clicked;
        Waiting.Enqueue(() =>
        {
            var pool = objc_autoreleasePoolPush();
            try
            {
                var content = Call(Call(objc_getClass("UNMutableNotificationContent"), "new"), "autorelease");
                Send(content, sel_registerName("setTitle:"), Text(title));
                Send(content, sel_registerName("setBody:"), Text(text));
                var request = Send(objc_getClass("UNNotificationRequest"), sel_registerName("requestWithIdentifier:content:trigger:"), Text(id), content, 0);
                Send(center, sel_registerName("addNotificationRequest:withCompletionHandler:"), request, _added);
            }
            finally { objc_autoreleasePoolPop(pool); }
        });
        Send(center, sel_registerName("requestAuthorizationWithOptions:completionHandler:"), options, _allowed);
    }

    static nint Open()
    {
        NativeLibrary.Load("/System/Library/Frameworks/UserNotifications.framework/UserNotifications");
        var type = objc_allocateClassPair(objc_getClass("NSObject"), "SwitchyardNotifications", 0);
        class_addMethod(type, sel_registerName("userNotificationCenter:willPresentNotification:withCompletionHandler:"), Marshal.GetFunctionPointerForDelegate(OnPresented), "v@:@@@?");
        class_addMethod(type, sel_registerName("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:"), Marshal.GetFunctionPointerForDelegate(OnAnswered), "v@:@@@?");
        objc_registerClassPair(type);
        (_allowed, _added) = (Block(Marshal.GetFunctionPointerForDelegate(OnAllowed)), Block(Marshal.GetFunctionPointerForDelegate(OnAdded)));
        var center = Call(objc_getClass("UNUserNotificationCenter"), "currentNotificationCenter");
        Send(center, sel_registerName("setDelegate:"), Call(type, "new")); // The centre does not own it, and it is never released.
        return center;
    }

    // A block is a struct: class, flags, reserved, function, descriptor. A global one is never copied or freed.
    static nint InvokeOf(nint block) => Marshal.ReadIntPtr(block, 16);

    static nint Block(nint function)
    {
        var descriptor = Marshal.AllocHGlobal(16);
        Marshal.WriteInt64(descriptor, 0, 0);
        Marshal.WriteInt64(descriptor, 8, 32);
        var block = Marshal.AllocHGlobal(32);
        Marshal.WriteIntPtr(block, 0, NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"));
        Marshal.WriteInt32(block, 8, 1 << 28);
        Marshal.WriteInt32(block, 12, 0);
        Marshal.WriteIntPtr(block, 16, function);
        Marshal.WriteIntPtr(block, 24, descriptor);
        return block;
    }
}
