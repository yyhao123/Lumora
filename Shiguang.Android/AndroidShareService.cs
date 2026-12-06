using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IShareService"/>: fires an
/// ACTION_SEND intent (text/plain) wrapped in a chooser, so the system
/// share sheet offers the user's own apps. Started from the application
/// context, hence the NewTask flag. Best-effort: any failure reports
/// <c>false</c> so the caller can toast instead of crashing.
/// </summary>
public sealed class AndroidShareService : IShareService
{
    public Task<bool> ShareTextAsync(string title, string text, CancellationToken cancellationToken = default)
    {
        try
        {
            var context = Application.Context;
            var sendIntent = new Intent(Intent.ActionSend);
            sendIntent.SetType("text/plain");
            sendIntent.PutExtra(Intent.ExtraSubject, title);
            sendIntent.PutExtra(Intent.ExtraText, text);

            var chooser = Intent.CreateChooser(sendIntent, title);
            chooser?.AddFlags(ActivityFlags.NewTask);
            if (chooser is null)
            {
                return Task.FromResult(false);
            }

            context.StartActivity(chooser);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}
