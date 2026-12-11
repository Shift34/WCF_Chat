using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;

namespace ChatClient.Cross.Android
{
    [Service(
        Name = "ru.wcfchat.client.CallKeepAliveService",
        Exported = false,
        ForegroundServiceType = ForegroundService.TypeMicrophone)]
    public sealed class CallKeepAliveService : Service
    {
        public const int NotificationId = 4402;
        public const string ChannelId = "wcf_call";
        public const string ChannelName = "Звонок";

        public override IBinder OnBind(Intent intent) => null;

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            try
            {
                EnsureChannel();
                var notification = new NotificationCompat.Builder(this, ChannelId)
                    .SetContentTitle("Звонок")
                    .SetContentText("Идёт разговор")
                    .SetSmallIcon(Resource.Drawable.ic_notification)
                    .SetOngoing(true)
                    .SetSilent(true)
                    .SetPriority((int)NotificationPriority.Low)
                    .SetCategory(NotificationCompat.CategoryCall)
                    .Build();

                if (OperatingSystem.IsAndroidVersionAtLeast(34))
                    StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
                else if (OperatingSystem.IsAndroidVersionAtLeast(29))
                {
                    try
                    {
                        StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
                    }
                    catch
                    {
                        StartForeground(NotificationId, notification);
                    }
                }
                else
                {
                    StartForeground(NotificationId, notification);
                }

                return StartCommandResult.Sticky;
            }
            catch
            {
                try { StopSelf(); } catch { }
                return StartCommandResult.NotSticky;
            }
        }

        public override void OnDestroy()
        {
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(24))
                    StopForeground(StopForegroundFlags.Remove);
                else
#pragma warning disable CA1422
                    StopForeground(true);
#pragma warning restore CA1422
            }
            catch
            {
            }

            base.OnDestroy();
        }

        private void EnsureChannel()
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(26))
                return;

            var manager = (NotificationManager)GetSystemService(NotificationService);
            if (manager == null)
                return;

            var channel = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
            {
                Description = "Удерживает звонок, когда приложение свёрнуто",
                LockscreenVisibility = NotificationVisibility.Public
            };
            channel.SetShowBadge(false);
            manager.CreateNotificationChannel(channel);
        }
    }
}
