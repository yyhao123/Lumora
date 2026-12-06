using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace Shiguang.Android;

// Avalonia 12: Android app initialization moved from the activity to an
// AvaloniaAndroidApplication<TApp> subclass (see Avalonia 12 breaking changes).
[Application]
public class AndroidApp : AvaloniaAndroidApplication<global::Shiguang.App.App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
