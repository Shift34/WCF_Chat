using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using ChatClient.Cross;

namespace ChatClient.Cross.Android
{
    [Activity(
        Label = "Анонимный чат",
        Theme = "@style/MyTheme.NoActionBar",
        MainLauncher = true,
        ScreenOrientation = ScreenOrientation.Portrait,
        WindowSoftInputMode = SoftInput.AdjustNothing,
        ConfigurationChanges = ConfigChanges.Orientation
            | ConfigChanges.ScreenSize
            | ConfigChanges.ScreenLayout
            | ConfigChanges.SmallestScreenSize
            | ConfigChanges.UiMode
            | ConfigChanges.Density
            | ConfigChanges.Keyboard
            | ConfigChanges.KeyboardHidden)]
    public class MainActivity : AvaloniaMainActivity<App>
    {
        protected override void OnCreate(Bundle savedInstanceState)
        {
            AndroidPermissions.Activity = this;
            CallDevices.Shared = new AndroidCallDevices();
            base.OnCreate(savedInstanceState);
            RequestedOrientation = ScreenOrientation.Portrait;
            if (Window != null)
                Window.SetSoftInputMode(SoftInput.AdjustNothing);
        }

        protected override void OnDestroy()
        {
            try { CallDevices.Shared?.SetCallActive(false); } catch { }
            base.OnDestroy();
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            AndroidPermissions.Complete(requestCode, grantResults);
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        }

        protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        {
            return base.CustomizeAppBuilder(builder)
                .WithInterFont();
        }

        public void StartCallKeepAlive()
        {
            try
            {
                EnsureNotificationPermission();
                if (CheckSelfPermission(global::Android.Manifest.Permission.RecordAudio) != Permission.Granted)
                    return;

                var intent = new Intent(this, typeof(CallKeepAliveService));
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    StartForegroundService(intent);
                else
                    StartService(intent);
            }
            catch
            {
            }
        }

        public void StopCallKeepAlive()
        {
            try
            {
                StopService(new Intent(this, typeof(CallKeepAliveService)));
            }
            catch
            {
            }
        }

        private void EnsureNotificationPermission()
        {
            try
            {
                if (!OperatingSystem.IsAndroidVersionAtLeast(33))
                    return;

                if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted)
                    return;

                RequestPermissions(new[] { global::Android.Manifest.Permission.PostNotifications }, 4403);
            }
            catch
            {
            }
        }
    }
}
